using System.Collections.Concurrent;
using System.Reflection;
using Intersect.Enums;
using Intersect.Framework.Core;
using Intersect.Framework.Core.GameObjects.Combat;
using Intersect.Framework.Core.GameObjects.Items;
using Intersect.Framework.Core.GameObjects.Maps.Attributes;
using Intersect.Framework.Core.GameObjects.NPCs;
using Intersect.Server.Database.PlayerData.Players;
using Intersect.Server.Database;
using Intersect.Server.Entities;
using Intersect.Server.Maps;
using Intersect.Server.General;
using Intersect.Utilities;
using NUnit.Framework;

namespace Intersect.Tests.Server;

[TestFixture, NonParallelizable]
public sealed class AdvancedCombatRuntimeTests
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(Player p, string name) => (T)typeof(Player).GetField(name, Hidden)!.GetValue(p)!;
    private static void Set(Player p, string name, object value) => typeof(Player).GetField(name, Hidden)!.SetValue(p, value);
    private sealed class World : IDisposable
    {
        private readonly Options _previous = Options.Instance;
        private readonly FieldInfo _formulaField = typeof(Formulas).GetField("_formulas", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object? _previousFormulas;
        internal readonly MapController Map;
        internal readonly MapInstance Instance;
        internal readonly Player Player;
        internal readonly Npc Enemy;
        private readonly ItemDescriptor _shield;
        internal World()
        {
            _previousFormulas = _formulaField.GetValue(null);
            _formulaField.SetValue(null,new Formulas { TrueDamage = "BaseDamage", PhysicalDamage = "BaseDamage", MagicDamage = "BaseDamage" });
            typeof(Options).GetProperty(nameof(Options.Instance))!.SetValue(null, new Options());
            Options.Instance.Combat.EnableAdvancedCombat = true;
            Options.Instance.Combat.AdvancedPlayerCombosEnabled = true;
            Options.Instance.Combat.AdvancedStaminaRegenPerSecond = 0;
            Map = new(Guid.NewGuid()); Map.SurroundingMaps = []; Map.SurroundingMapIds = [];
            MapController.Lookup.Set(Map.Id, Map);
            Instance = new(Map, MapInstance.OverworldInstanceId, null!);
            ((ConcurrentDictionary<Guid, MapInstance>)typeof(MapController).GetField("mInstances", Hidden)!.GetValue(Map)!).TryAdd(Instance.MapInstanceId, Instance);
            Player = new() { InGame = true, MapId = Map.Id, MapInstanceId = Instance.MapInstanceId, X = 4, Y = 4,
                Items = new(8, InventorySlot.Create) };
            GC.SuppressFinalize(Player); Player.Items.FillToCapacity();
            Player.Equipment = Enumerable.Repeat(-1, Options.Instance.Equipment.Slots.Count).ToArray();
            Player.SetMaxVital(Vital.Health, 1000); Player.SetVital(Vital.Health, 1000);
            var descriptor = new NPCDescriptor(Guid.NewGuid()) { Damage = 10, DamageType = (int)DamageType.True };
            descriptor.MaxVitals[(int)Vital.Health] = 1000;
            Enemy = new(descriptor) { MapId = Map.Id, MapInstanceId = Instance.MapInstanceId, X = 4, Y = 3, Dir = Direction.Down };
            GC.SuppressFinalize(Enemy);
            _shield = new(Guid.NewGuid()) { ItemType = ItemType.Equipment, EquipmentSlot = Options.Instance.Equipment.ShieldSlot };
            ItemDescriptor.Lookup.Set(_shield.Id, _shield);
            Player.Items[0].Set(new Item(_shield.Id, 1)); Player.Equipment[Options.Instance.Equipment.ShieldSlot] = 0;
            Instance.AddEntity(Player); Instance.AddEntity(Enemy);
        }
        internal int Stamina => Field<AdvancedCombatStamina>(Player, "_advancedStamina").Current;
        internal void Parry()
        {
            Player.IsBlocking = true; Player.RegisterAdvancedParry();
            Assert.That(Player.TryAdvancedPerfectParry(Enemy, Timing.Global.Milliseconds), Is.True);
            Player.IsBlocking = false;
        }
        public void Dispose()
        {
            Map.ClearAllInstances(); MapController.Lookup.Delete(Map); ItemDescriptor.Lookup.Delete(_shield);
            _formulaField.SetValue(null,_previousFormulas);
            typeof(Options).GetProperty(nameof(Options.Instance))!.SetValue(null, _previous);
        }
    }

    [TestCase(-2)] [TestCase(-1)] [TestCase(8)] [TestCase(255)]
    public void InvalidDirectionsCannotMoveSpendOrCreateProtection(int direction)
    {
        using var w = new World();
        Assert.DoesNotThrow(() => w.Player.TryAdvancedDodge((Direction)direction));
        Assert.That((w.Player.X,w.Player.Y), Is.EqualTo((4,4)));
        Assert.That(w.Stamina, Is.EqualTo(100)); Assert.That(w.Player.IsAdvancedDodging(Timing.Global.Milliseconds), Is.False);
    }

    [TestCase("wall")] [TestCase("ship")] [TestCase("disabled")] [TestCase("dead")]
    public void UnavailableDodgeDoesNotSpendStamina(string reason)
    {
        using var w = new World();
        if (reason == "wall") w.Map.Attributes[5,4] = new MapBlockedAttribute();
        if (reason == "ship") w.Player.BoardedShipId = Guid.NewGuid();
        if (reason == "disabled") Options.Instance.Combat.EnableAdvancedCombat = false;
        if (reason == "dead") w.Player.IsDead = true;
        w.Player.TryAdvancedDodge(Direction.Right);
        Assert.That((w.Player.X,w.Player.Y), Is.EqualTo((4,4))); Assert.That(w.Stamina, Is.EqualTo(100));
        Assert.That(Field<long>(w.Player,"_advancedNextDodgeAt"), Is.Zero);
    }

    [Test]
    public void NativeDodgeMovesOneTileAndChargesOnlyOnceDuringCooldown()
    {
        using var w = new World(); w.Player.TryAdvancedDodge(Direction.Right);
        Assert.That((w.Player.X,w.Player.Y), Is.EqualTo((5,4))); Assert.That(w.Stamina, Is.EqualTo(75));
        w.Player.TryAdvancedDodge(Direction.Right);
        Assert.That((w.Player.X,w.Player.Y), Is.EqualTo((5,4))); Assert.That(w.Stamina, Is.EqualTo(75));
    }

    [TestCase("map")] [TestCase("instance")] [TestCase("death")] [TestCase("ship")]
    public void ParryAndDodgeProtectionCannotFollowThePlayerOutOfCombatContext(string change)
    {
        using var w = new World(); w.Parry();
        Set(w.Player,"_advancedDodgeProtectionUntil",long.MaxValue);
        if (change == "map") w.Player.MapId = Guid.NewGuid();
        if (change == "instance") w.Player.MapInstanceId = Guid.NewGuid();
        if (change == "death") w.Player.IsDead = true;
        if (change == "ship") w.Player.BoardedShipId = Guid.NewGuid();
        Assert.That(w.Player.IsAdvancedDodging(Timing.Global.Milliseconds), Is.False);
        Assert.That(w.Player.ConsumeAdvancedCounter(w.Enemy.Id), Is.False);
        Assert.That(w.Stamina, Is.EqualTo(85));
    }

    [Test]
    public void PerfectParryIsSingleUseAndCounterRequiresTheOriginalEnemy()
    {
        using var w = new World(); w.Parry();
        w.Player.IsBlocking = true;
        Assert.That(w.Player.TryAdvancedPerfectParry(w.Enemy,Timing.Global.Milliseconds), Is.False);
        Assert.That(w.Player.ConsumeAdvancedCounter(Guid.NewGuid()), Is.False);
        Assert.That(w.Player.ConsumeAdvancedCounter(w.Enemy.Id), Is.True);
        Assert.That(w.Player.ConsumeAdvancedCounter(w.Enemy.Id), Is.False);
        Assert.That(w.Stamina, Is.EqualTo(75));
    }

    [Test]
    public void NewParryOnAnotherMapCannotRevivePreviousDodgeOrCounter()
    {
        using var w = new World(); w.Parry();
        Set(w.Player, "_advancedDodgeProtectionUntil", long.MaxValue);
        w.Player.MapId = Guid.NewGuid();
        w.Player.IsBlocking = true;
        w.Player.RegisterAdvancedParry();
        Assert.That(w.Player.IsAdvancedDodging(Timing.Global.Milliseconds), Is.False);
        Assert.That(w.Player.ConsumeAdvancedCounter(w.Enemy.Id), Is.False);
    }

    [Test]
    public void RangedAutoAttackCannotConsumeTheMeleeCounterWindow()
    {
        using var w = new World(); w.Parry();
        // This tests attack routing, not wall-clock expiry during a cold attack path.
        Set(w.Player, "_advancedCounterUntil", long.MaxValue);
        w.Player.Attack(w.Enemy, 10, 0, DamageType.True, Stat.Attack, 0, 0, 1, isAutoAttack:true);
        Assert.That(w.Stamina, Is.EqualTo(85));
        Assert.That(w.Player.ConsumeAdvancedCounter(w.Enemy.Id), Is.True);
    }

    [Test]
    public void ExpiredCounterCannotConsumeStaminaOrAttack()
    {
        using var w = new World(); w.Parry();
        Set(w.Player, "_advancedCounterUntil", Timing.Global.Milliseconds - 1);
        Assert.That(w.Player.ConsumeAdvancedCounter(w.Enemy.Id), Is.False);
        Assert.That(w.Stamina, Is.EqualTo(85));
    }

    [Test]
    public void WarnedFootprintStaysFixedAndNeverHitsAnotherInstance()
    {
        using var w = new World();
        w.Enemy.Descriptor.AdvancedTelegraphShape = (int)CombatTelegraphShape.Circle;
        w.Enemy.Descriptor.AdvancedTelegraphRange = 2;
        var bystander = new Player { InGame=true,MapId=w.Map.Id,MapInstanceId=w.Instance.MapInstanceId,X=4,Y=4 };
        var outsider = new Player { InGame=true,MapId=w.Map.Id,MapInstanceId=Guid.NewGuid(),X=4,Y=4 };
        foreach(var p in new[]{bystander,outsider}) { GC.SuppressFinalize(p); p.SetMaxVital(Vital.Health,1000);p.SetVital(Vital.Health,1000);w.Instance.AddEntity(p); }
        var startingHealth = w.Player.GetVital(Vital.Health);
        var bystanderHealth = bystander.GetVital(Vital.Health);
        var outsiderHealth = outsider.GetVital(Vital.Health);
        typeof(Npc).GetMethod("BeginAdvancedTelegraph",Hidden)!.Invoke(w.Enemy,[w.Player]);
        w.Player.X=9;w.Player.Y=9;
        var impact=(long)typeof(Npc).GetField("_advancedTelegraphEnd",Hidden)!.GetValue(w.Enemy)!;
        typeof(Npc).GetMethod("ProcessAdvancedTelegraph",Hidden)!.Invoke(w.Enemy,[impact]);
        Assert.That(w.Player.GetVital(Vital.Health),Is.EqualTo(startingHealth),"Moving out avoids the frozen zone.");
        Assert.That(bystander.GetVital(Vital.Health),Is.EqualTo(bystanderHealth - 10));
        Assert.That(outsider.GetVital(Vital.Health),Is.EqualTo(outsiderHealth));
        typeof(Npc).GetMethod("ProcessAdvancedTelegraph",Hidden)!.Invoke(w.Enemy,[impact+1]);
        Assert.That(bystander.GetVital(Vital.Health),Is.EqualTo(bystanderHealth - 10),"An expired warning cannot hit twice.");
    }
}
