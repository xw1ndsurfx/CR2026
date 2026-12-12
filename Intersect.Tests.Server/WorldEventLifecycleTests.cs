using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Intersect.Enums;
using Intersect.Framework.Core.GameObjects.NPCs;
using Intersect.Framework.Core.WorldEvents.Invasions;
using Intersect.Framework.Core.WorldEvents.WorldBosses;
using Intersect.Server.Entities;
using Intersect.Server.Maps;
using Intersect.Server.WorldEvents.Invasions;
using Intersect.Server.WorldEvents.WorldBosses;
using NUnit.Framework;

namespace Intersect.Tests.Server;

[TestFixture, NonParallelizable]
public sealed class WorldEventLifecycleTests
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private static FieldInfo Field(Type type, string name) => type.GetField(name, Static)!;
    private static object Get(object value, string name) => value.GetType().GetProperty(name)!.GetValue(value)!;
    private static void Set(object value, string name, object next) => value.GetType().GetProperty(name)!.SetValue(value, next);

    private sealed class World : IDisposable
    {
        private readonly Options _options = Options.Instance;
        private readonly object? _nextBoss = Field(typeof(WorldBossRuntime), "_nextCheckAt").GetValue(null);
        internal readonly MapController Map;
        internal readonly Player[] Players;
        internal readonly Npc Npc;
        internal readonly object Session;
        internal readonly WorldBossDefinition Boss;
        internal readonly InvasionDefinition Invasion;
        private readonly bool _invasion;
        private readonly ConcurrentDictionary<Guid, Player> _online = (ConcurrentDictionary<Guid, Player>)Field(typeof(Player), "OnlinePlayersById").GetValue(null)!;
        internal World(bool invasion = false)
        {
            _invasion = invasion;
            typeof(Options).GetProperty(nameof(Options.Instance))!.SetValue(null, new Options());
            Map = new(Guid.NewGuid()) { SurroundingMaps = [], SurroundingMapIds = [] };
            MapController.Lookup.Set(Map.Id, Map);
            Players = Enumerable.Range(0, 3).Select(i => NewPlayer(Guid.NewGuid(), i)).ToArray();
            Npc = new(new NPCDescriptor(Guid.NewGuid())) { MapId = Map.Id, MapInstanceId = Guid.Empty };
            GC.SuppressFinalize(Npc); Npc.SetMaxVital(Vital.Health, 100); Npc.SetVital(Vital.Health, 100);
            Boss = new() { Id = Guid.NewGuid(), MapId = Map.Id, RewardExperience = 20,
                MinimumContributionPercent = 10, FirstPlaceBonusPercent = 0, SecondPlaceBonusPercent = 0, ThirdPlaceBonusPercent = 0 };
            Invasion = new() { Id = Guid.NewGuid(), TargetMapId = Map.Id, RewardExperience = 20,
                Waves = [new() { Spawns = [new() { SpawnMapId = Map.Id }] }] };
            var runtime = invasion ? typeof(InvasionRuntime) : typeof(WorldBossRuntime);
            Session = Activator.CreateInstance(runtime.GetNestedType(invasion ? "Session" : "ActiveBoss", BindingFlags.NonPublic)!, true)!;
            Set(Session, "Definition", invasion ? Invasion : Boss);
            if (invasion)
            {
                Set(Session, "Objectives", typeof(InvasionRuntime).GetMethod("CreateDefenseTargets", Static)!.Invoke(null, [Invasion])!);
                Set(Session, "WaveIndex", 0); Set(Session, "TargetMapId", Map.Id);
                Npc.InvasionSessionId = (Guid)Get(Session, "SessionId");
                ((IDictionary)Field(runtime, "SessionsById").GetValue(null)!).Add(Npc.InvasionSessionId, Session);
            }
            else
            {
                Set(Session, "Npc", Npc); Set(Session, "ExpiresAtMs", 10000L);
                ((IDictionary)Field(runtime, "Active").GetValue(null)!).Add(Boss.Id, Session);
                ((IDictionary)Field(runtime, "ActiveByNpcId").GetValue(null)!).Add(Npc.Id, Session);
                Field(runtime, "_nextCheckAt").SetValue(null, long.MaxValue);
            }
        }
        internal Player NewPlayer(Guid id, int i = 0)
        {
            var p = new Player { Id = id, Name = "Defender " + i, Level = 10, InGame = true,
                MapId = Map.Id, MapInstanceId = Guid.Empty,
                Equipment = Enumerable.Repeat(-1, Options.Instance.Equipment.Slots.Count).ToArray() };
            GC.SuppressFinalize(p); p.SetMaxVital(Vital.Health, 100); p.SetVital(Vital.Health, 100);
            _online[p.Id] = p; return p;
        }
        internal IDictionary Damage => (IDictionary)Get(Session, _invasion ? "ContributionDamage" : "Damage");
        internal IDictionary Healing => (IDictionary)Get(Session, "ContributionHealing");
        internal void FinishInvasion(bool victory, bool invalid = false) =>
            typeof(InvasionRuntime).GetMethod("Finish", Static)!.Invoke(null, [Session, victory, invalid]);
        public void Dispose()
        {
            foreach (var p in Players) _online.TryRemove(p.Id, out _);
            if (_invasion)
            {
                ((IDictionary)Field(typeof(InvasionRuntime), "SessionsById").GetValue(null)!).Remove(Npc.InvasionSessionId);
                typeof(InvasionRuntime).GetMethod("RefreshSimulationMaps", Static)!.Invoke(null, null);
            }
            else
            {
                ((IDictionary)Field(typeof(WorldBossRuntime), "Active").GetValue(null)!).Remove(Boss.Id);
                ((IDictionary)Field(typeof(WorldBossRuntime), "ActiveByNpcId").GetValue(null)!).Remove(Npc.Id);
            }
            Field(typeof(WorldBossRuntime), "_nextCheckAt").SetValue(null, _nextBoss);
            MapController.Lookup.Delete(Map);
            typeof(Options).GetProperty(nameof(Options.Instance))!.SetValue(null, _options);
        }
    }

    [TestCase("disposed")]
    [TestCase("despawned")]
    [TestCase("expired")]
    public void RemovedBossDoesNotAwardVictoryExperience(string reason)
    {
        using var w = new World();
        WorldBossRuntime.RegisterContribution(w.Npc, w.Players[0], 100);
        if (reason == "disposed") w.Npc.Dispose();
        if (reason == "despawned") w.Npc.Die(false);
        WorldBossRuntime.Update(reason == "expired" ? 10000 : 1);
        Assert.That(w.Players[0].Exp, Is.Zero, "Removing a live boss is not a combat victory.");
        Assert.That(WorldBossRuntime.PublicStatusSnapshot().Any(x => x.BossId == w.Boss.Id), Is.False);
    }

    [TestCase(1L)]
    [TestCase(10000L)]
    public void BossVictoryUsesContributionThresholdAndAwardsOnlyOnceAfterReconnect(long now)
    {
        using var w = new World();
        WorldBossRuntime.RegisterContribution(w.Npc, w.Players[0], 90);
        WorldBossRuntime.RegisterContribution(w.Npc, w.Players[1], 1);
        var returning = w.NewPlayer(w.Players[0].Id);
        WorldBossRuntime.OnNpcDied(w.Npc); WorldBossRuntime.OnNpcDied(w.Npc);
        WorldBossRuntime.Update(now); WorldBossRuntime.Update(now + 1);
        Assert.Multiple(() =>
        {
            Assert.That(returning.Exp, Is.EqualTo(20));
            Assert.That(w.Players[0].Exp, Is.Zero, "The obsolete player object must not receive rewards.");
            Assert.That(w.Players[1].Exp, Is.Zero, "Below the configured threshold.");
            Assert.That(w.Players[2].Exp, Is.Zero, "Spectators do not earn participation EXP.");
        });
    }

    [Test]
    public void BossDoesNotAcceptContributionAfterTerminalSignal()
    {
        using var w = new World();
        WorldBossRuntime.RegisterContribution(w.Npc, w.Players[0], 20);
        WorldBossRuntime.OnNpcDied(w.Npc);
        WorldBossRuntime.RegisterContribution(w.Npc, w.Players[1], 900);
        Assert.That(w.Damage.Contains(w.Players[1].Id), Is.False);
    }

    [Test]
    public void NativeBossDeathAtZeroHealthRemainsAVictoryWithoutItemLoot()
    {
        using var w = new World();
        WorldBossRuntime.RegisterContribution(w.Npc, w.Players[0], 100);
        w.Npc.SetVital(Vital.Health, 0); w.Npc.Die(false);
        WorldBossRuntime.Update(1);
        Assert.That(w.Players[0].Exp, Is.EqualTo(20));
    }

    [Test]
    public void InvasionCountsHealingAndDamageAndFinishesOnce()
    {
        using var w = new World(invasion: true);
        InvasionRuntime.RegisterContribution(w.Npc, w.Players[0], 100);
        InvasionRuntime.RegisterHealingContribution(w.Players[1], w.Players[0], 100);
        w.FinishInvasion(true); w.FinishInvasion(true);
        Assert.Multiple(() =>
        {
            Assert.That(w.Players[0].Exp, Is.EqualTo(20));
            Assert.That(w.Players[1].Exp, Is.EqualTo(20));
            Assert.That(w.Players[2].Exp, Is.Zero);
            Assert.That(InvasionProgressRuntime.Get(w.Players[0], w.Invasion.Id, InvasionProgressMetric.Victories), Is.EqualTo(1));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FailedInvasionNeverPaysVictoryReward(bool invalid)
    {
        using var w = new World(invasion: true);
        InvasionRuntime.RegisterContribution(w.Npc, w.Players[0], 50);
        w.FinishInvasion(false, invalid);
        Assert.That(w.Players[0].Exp, Is.Zero);
        Assert.That(InvasionProgressRuntime.Get(w.Players[0], w.Invasion.Id, InvasionProgressMetric.Defeats), Is.EqualTo(invalid ? 0 : 1));
    }

    [Test]
    public void CompletedInvasionRejectsFurtherDamageContributions()
    {
        using var w = new World(invasion: true);
        w.FinishInvasion(false, invalid: true);
        InvasionRuntime.RegisterContribution(w.Npc, w.Players[0], 100);
        Assert.That(w.Damage.Count, Is.Zero);
    }

    [Test]
    public void ReturningInvasionDefenderKeepsContributionOnTheNewPlayerObject()
    {
        using var w = new World(invasion: true);
        InvasionRuntime.RegisterContribution(w.Npc, w.Players[0], 100);
        var returning = w.NewPlayer(w.Players[0].Id);
        w.FinishInvasion(true); w.FinishInvasion(true);
        Assert.That(returning.Exp, Is.EqualTo(20));
        Assert.That(w.Players[0].Exp, Is.Zero);
        Assert.That(InvasionProgressRuntime.Get(returning, w.Invasion.Id, InvasionProgressMetric.Victories), Is.EqualTo(1));
    }

    [Test]
    public void HealingDefendersOnTheInvadersCurrentRouteStillCounts()
    {
        using var w = new World(invasion: true);
        InvasionRuntime.RegisterContribution(w.Npc, w.Players[0], 100);
        var route = Guid.NewGuid();
        w.Npc.MapId = w.Players[0].MapId = w.Players[1].MapId = route;
        ((IDictionary)Get(w.Session, "ActiveNpcs")).Add(w.Npc.Id, w.Npc);
        typeof(InvasionRuntime).GetMethod("RefreshSimulationMaps", Static)!.Invoke(null, null);
        InvasionRuntime.RegisterHealingContribution(w.Players[1], w.Players[0], 20);
        Assert.That(w.Healing[w.Players[1].Id], Is.EqualTo(20L));
    }

    [TestCase("private-instance")]
    [TestCase("other-map")]
    [TestCase("disconnected")]
    public void HealingOutsideAnActiveInvasionDoesNotCreateParticipation(string location)
    {
        using var w = new World(invasion: true);
        InvasionRuntime.RegisterContribution(w.Npc, w.Players[0], 100);
        if (location == "private-instance") w.Players[0].MapInstanceId = w.Players[1].MapInstanceId = Guid.NewGuid();
        if (location == "other-map") w.Players[0].MapId = w.Players[1].MapId = Guid.NewGuid();
        if (location == "disconnected") w.Players[1].InGame = false;
        InvasionRuntime.RegisterHealingContribution(w.Players[1], w.Players[0], 100);
        Assert.That(w.Healing.Count, Is.Zero, "A past defender cannot grant invasion credit from an unrelated activity.");
    }
}
