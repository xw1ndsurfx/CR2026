using System.Collections.Concurrent;
using Intersect.Core;
using Intersect.Enums;
using Intersect.Framework.Core;
using Intersect.Framework.Core.GameObjects.Animations;
using Intersect.Framework.Core.GameObjects.Items;
using Intersect.Framework.Core.GameObjects.Maps;
using Intersect.Framework.Core.GameObjects.NPCs;
using Intersect.GameObjects;
using Intersect.Network.Packets.Server;
using Intersect.Server.Database;
using Intersect.Server.Database.PlayerData.Players;
using Intersect.Server.Dungeons;
using Intersect.Server.Entities.Combat;
using Intersect.Server.Entities.Events;
using Intersect.Server.Entities.Pathfinding;
using Intersect.Server.Framework.Entities;
using Intersect.Server.Framework.Items;
using Intersect.Server.Maps;
using Intersect.Server.Networking;
using Intersect.Server.WorldEvents.Invasions;
using Intersect.Utilities;
using Microsoft.Extensions.Logging;
using Stat = Intersect.Enums.Stat;

namespace Intersect.Server.Entities;


public partial class Npc : Entity
{

    //Spell casting
    public long CastFreq;

    // Used only by ordinary NPCs with per-spell intervals configured.
    private long[] _nextIndividualSpellCastAt = [];

    /// <summary>
    /// Damage Map - Keep track of who is doing the most damage to this npc and focus accordingly
    /// </summary>
    public ConcurrentDictionary<Entity, long> DamageMap = new ConcurrentDictionary<Entity, long>();

    public ConcurrentDictionary<Guid, bool> LootMap = new ConcurrentDictionary<Guid, bool>();

    public Guid[] LootMapCache = Array.Empty<Guid>();

    /// <summary>
    /// Returns the entity that ranks the highest on this NPC's damage map.
    /// </summary>
    public Entity DamageMapHighest
    {
        get
        {
            long damage = 0;
            Entity top = null;
            foreach (var pair in DamageMap)
            {
                // Only include players on the current instance
                if (pair.Value > damage && pair.Key.MapInstanceId == MapInstanceId)
                {
                    top = pair.Key;
                    damage = pair.Value;
                }
            }
            return top;
        }
    }

    public bool Despawnable;

    [Newtonsoft.Json.JsonIgnore]
    public Player? PetOwner { get; set; }

    // Scheduled invasion metadata. These NPCs still use normal combat/loot rules,
    // but return to the configured invasion objective whenever they have no combat target.
    public Guid InvasionSessionId { get; set; }
    public Guid InvasionDefinitionId { get; set; }
    public bool InvasionBoss { get; set; }
    public Guid InvasionTargetMapId { get; set; }
    public int InvasionTargetX { get; set; }
    public int InvasionTargetY { get; set; }
    public int InvasionObjectiveDamage { get; set; }
    public int InvasionScaledLevel { get; set; }
    public int InvasionScalingPlayerCount { get; set; }
    public double InvasionHealthMultiplier { get; set; } = 1d;
    public double InvasionBaseDamageMultiplier { get; set; } = 1d;
    public double InvasionDamageMultiplier { get; set; } = 1d;
    internal Guid DungeonModifierRunId;
    internal long DungeonBaseHealth;
    internal int DungeonDamagePercent = 100;

    //Moving
    public long LastRandomMove;
    private byte _randomMoveRange;

    // Smart movement state. These values are runtime-only and intentionally do
    // not change NPC data. They keep roaming coherent and prevent oscillation
    // when pathfinding encounters temporary blockers.
    private static readonly Direction[] SmartMoveDirections =
    [
        Direction.Up,
        Direction.Down,
        Direction.Left,
        Direction.Right,
        Direction.UpLeft,
        Direction.UpRight,
        Direction.DownRight,
        Direction.DownLeft,
    ];

    private Direction _lastSmartMoveDirection = Direction.None;
    private long _nextTacticalReposition;
    private Guid _roamHomeMapId = Guid.Empty;
    private int _roamHomeX;
    private int _roamHomeY;
    private bool _roamHomeInitialized;

    //Pathfinding
    private Pathfinder mPathFinder;

    private Task mPathfindingTask;

    public byte Range;
    private volatile bool _boardingCombatant;
    private byte CombatMovement => _boardingCombatant ? (byte)NpcMovement.StandStill : Descriptor.Movement;

    internal void ConfigureBoardingCombat(bool enabled = true)
    {
        if (PetOwner != null) return; // A pet-capable template on the deck is still an enemy; summoned companions have an owner.
        if (!enabled)
        {
            _boardingCombatant = false;
            Range = (byte)Math.Clamp(Descriptor.SightRange, 0, byte.MaxValue);
            return;
        }
        _boardingCombatant = true;
        Range = (byte)Math.Min(byte.MaxValue, Math.Ceiling(Math.Sqrt(
            (double)Options.Instance.Map.MapWidth * Options.Instance.Map.MapWidth +
            (double)Options.Instance.Map.MapHeight * Options.Instance.Map.MapHeight)));
    }


    //Respawn/Despawn
    public long RespawnTime;

    public long FindTargetWaitTime;
    public int FindTargetDelay = 500;

    private int mTargetFailCounter = 0;
    private int mTargetFailMax = 10;

    private int mResetDistance = 0;
    private int mResetCounter = 0;
    private int mResetMax = 100;
    private bool mResetting = false;

    /// <summary>
    /// The map on which this NPC was "aggro'd" and started chasing a target.
    /// </summary>
    public MapController AggroCenterMap;

    /// <summary>
    /// The X value on which this NPC was "aggro'd" and started chasing a target.
    /// </summary>
    public int AggroCenterX;

    /// <summary>
    /// The Y value on which this NPC was "aggro'd" and started chasing a target.
    /// </summary>
    public int AggroCenterY;

    /// <summary>
    /// The Z value on which this NPC was "aggro'd" and started chasing a target.
    /// </summary>
    public int AggroCenterZ;

    public Npc(NPCDescriptor npcDescriptor, bool despawnable = false) : base()
    {
        Name = npcDescriptor.Name;
        Sprite = npcDescriptor.Sprite;
        Color = npcDescriptor.Color;
        Level = npcDescriptor.Level;
        Immunities = npcDescriptor.Immunities;
        Descriptor = npcDescriptor;
        Despawnable = despawnable;

        for (var i = 0; i < Enum.GetValues<Stat>().Length; i++)
        {
            BaseStats[i] = npcDescriptor.Stats[i];
            Stat[i] = new Combat.Stat((Stat)i, this);
        }

        var spellSlot = 0;
        for (var I = 0; I < Descriptor.Spells.Count; I++)
        {
            var slot = new SpellSlot(spellSlot);
            slot.Set(new Spell(Descriptor.Spells[I]));
            Spells.Add(slot);
            spellSlot++;
        }

        //Give NPC Drops
        var itemSlot = 0;
        foreach (var drop in npcDescriptor.Drops)
        {
            var slot = new InventorySlot(itemSlot);
            slot.Set(new Item(drop.ItemId, Randomization.Next(drop.MinQuantity, drop.MaxQuantity + 1)));
            slot.DropChance = drop.Chance;
            Items.Add(slot);
            itemSlot++;
        }

        for (var i = 0; i < Enum.GetValues<Vital>().Length; i++)
        {
            SetMaxVital(i, npcDescriptor.MaxVitals[i]);
            SetVital(i, npcDescriptor.MaxVitals[i]);
        }

        Range = (byte)npcDescriptor.SightRange;
        mPathFinder = new Pathfinder(this);
    }

    public NPCDescriptor Descriptor { get; private set; }

    private bool IsStunnedOrSleeping => CachedStatuses.Any(PredicateStunnedOrSleeping);

    private bool IsUnableToCastSpells => CachedStatuses.Any(PredicateUnableToCastSpells);

    public override EntityType GetEntityType()
    {
        return EntityType.GlobalEntity;
    }

    public override void Die(bool generateLoot = true, Entity killer = null)
    {
        lock (EntityLock)
        {
            if (PetOwner is { } owner)
            {
                base.Die(false, null);
                owner.OnPetDied(this);
                if (MapController.TryGetInstanceFromMap(MapId, MapInstanceId, out var petMap))
                    petMap.RemoveEntity(this);
                PacketSender.SendEntityDie(this);
                PacketSender.SendEntityLeave(this);
                return;
            }

            base.Die(generateLoot, killer);

            AggroCenterMap = null;
            AggroCenterX = 0;
            AggroCenterY = 0;
            AggroCenterZ = 0;

            if (Descriptor.DeathAnimationId != Guid.Empty)
            {
                PacketSender.SendAnimationToProximity(
                    Descriptor.DeathAnimationId,
                    -1,
                    Guid.Empty,
                    MapId,
                    X,
                    Y,
                    Direction.None,
                    MapInstanceId,
                    durationMilliseconds: Math.Clamp(Descriptor.DeathAnimationDurationSeconds, 0, 600) * 1000
                );
            }

            Intersect.Server.WorldEvents.WorldBosses.WorldBossRuntime.OnNpcDied(this,
                defeated: killer != null || GetVital(Vital.Health) <= 0);
            DungeonRunRuntime.OnNpcDied(this,killer);

            if (MapController.TryGetInstanceFromMap(MapId, MapInstanceId, out var instance))
            {
                instance.RemoveEntity(this);
            }
            PacketSender.SendEntityDie(this);
            PacketSender.SendEntityLeave(this);
        }
    }

    protected override bool ShouldDropItem(Entity killer, ItemDescriptor itemDescriptor, Item item, float dropRateModifier, out Guid lootOwner)
    {
        lootOwner = (killer as Player)?.Id ?? (killer as Npc)?.PetOwner?.Id ?? Id;
        var bonus=Intersect.Server.WorldEvents.WorldActivitiesRuntime.Current.LootBonusAt(DateTimeOffset.Now)+(((killer as Player)??(killer as Npc)?.PetOwner)?.PersonalLootBonus??0);
        return base.ShouldDropItem(killer, itemDescriptor, item, dropRateModifier*(1+bonus/100f), out _);
    }

    public bool TargetHasStealth(Entity target)
    {
        return target == null || target.CachedStatuses.Any(s => s.Type == SpellEffect.Stealth);
    }

    //Targeting
    public void AssignTarget(Entity? entity)
    {
        // Are we resetting? If so, do not allow for a new target.
        var pathTarget = mPathFinder?.GetTarget();
        if (AggroCenterMap != null && pathTarget != null &&
            pathTarget.TargetMapId == AggroCenterMap.Id && pathTarget.TargetX == AggroCenterX && pathTarget.TargetY == AggroCenterY)
        {
            return;
        }

        var oldTarget = Target;

        //Why are we doing all of this logic if we are assigning a target that we already have?
        if (entity != null && entity != Target)
        {
            // Can't assign a new target if taunted, unless we're resetting their target somehow.
            // Also make sure the taunter is in range.. If they're dead or gone, we go for someone else!
            if ((pathTarget != null && AggroCenterMap != null && (pathTarget.TargetMapId != AggroCenterMap.Id || pathTarget.TargetX != AggroCenterX || pathTarget.TargetY != AggroCenterY)))
            {
                foreach (var status in CachedStatuses)
                {
                    if (status.Type == SpellEffect.Taunt && entity != status.Attacker && GetDistanceTo(status.Attacker) != 9999)
                    {
                        return;
                    }
                }
            }

            if (entity is Projectile projectile)
            {
                if (projectile.Owner != this && !projectile.HasStatusEffect(SpellEffect.Stealth))
                {
                    Target = projectile.Owner;
                }
            }
            else if (entity is Npc npc)
            {
                if ((PetOwner == null && !Descriptor.NpcVsNpcEnabled && !(npc.PetOwner != null && npc.Target == this)) || (PetOwner == null && Descriptor == npc.Descriptor && !Descriptor.AttackAllies))
                {
                    return;
                }

                if (CanTarget(entity))
                {
                    Target = entity;
                }
            }
            else if (entity is Player player)
            {
                //TODO Make sure that the npc can target the player
                if (CanTarget(player))
                {
                    Target = player;
                }
            }
            else if (CanTarget(entity))
            {
                Target = entity;
            }

            // Are we configured to handle resetting NPCs after they chase a target for a specified amount of tiles?
            if (Options.Instance.Npc.AllowResetRadius)
            {
                // Are we configured to allow new reset locations before they move to their original location, or do we simply not have an original location yet?
                if (Options.Instance.Npc.AllowNewResetLocationBeforeFinish || AggroCenterMap == null)
                {
                    AggroCenterMap = Map;
                    AggroCenterX = X;
                    AggroCenterY = Y;
                    AggroCenterZ = Z;
                }
            }
        }
        else
        {
            Target = entity;
        }

        if (Target != oldTarget)
        {
            CombatTimer = Timing.Global.Milliseconds + Options.Instance.Combat.CombatTime;
            PacketSender.SendNpcAggressionToProximity(this);
        }
        mTargetFailCounter = 0;
    }

    public override bool CanTarget(Entity entity)
    {
        if (entity is Player { IsDialogueProtected: true }) return false;
        // Boarding combat uses its own instance; overworld sailors are not land targets.
        if (entity is Player { NavalShipId: var ship } && ship != Guid.Empty) return false;
        if (PetOwner is { } owner)
            return entity is Npc { PetOwner: null } enemy && !enemy.IsAllyOf(owner) && base.CanTarget(entity);

        // ReSharper disable once InvertIf
        if (entity is Npc npc)
        {
            if (!Descriptor.NpcVsNpcEnabled && !(npc.PetOwner != null && npc.Target == this))
            {
                return false;
            }

            // ReSharper disable once InvertIf
            if (Descriptor == npc.Descriptor && !Descriptor.AttackAllies)
            {
                return false;
            }
        }

        return base.CanTarget(entity);
    }

    public void RemoveFromDamageMap(Entity en)
    {
        DamageMap.TryRemove(en, out _);
    }

    public void RemoveTarget()
    {
        AssignTarget(null);
    }

    public override int CalculateAttackTime()
    {
        if (Descriptor.AttackSpeedModifier == 1) //Static
        {
            return Descriptor.AttackSpeedValue;
        }

        return base.CalculateAttackTime();
    }

    public override bool CanAttack(Entity entity, SpellDescriptor spell)
    {
        // Recheck at impact too: already-cast spells and projectiles must not bypass dialogue protection.
        if (entity is Player { IsDialogueProtected: true } && spell?.Combat?.Friendly != true) return false;
        if (!base.CanAttack(entity, spell))
        {
            return false;
        }

        if (entity is EventPageInstance)
        {
            return false;
        }

        //Check if the attacker is stunned or blinded.
        foreach (var status in CachedStatuses)
        {
            if (status.Type == SpellEffect.Stun || status.Type == SpellEffect.Sleep)
            {
                return false;
            }
        }

        if (entity.HasStatusEffect(SpellEffect.Stealth))
        {
            // if spell is area or projectile, we can attack without knowing the target location
            if (spell?.Combat is { TargetType: SpellTargetType.AoE or SpellTargetType.Projectile })
            {
                return true;
            }

            // this is for handle aoe when target is single target, we can hit the target if it's in the radius
            if (spell?.Combat.TargetType == SpellTargetType.Single && spell.Combat.HitRadius > 0 && InRangeOf(entity, spell.Combat.HitRadius))
            {
                return true;
            }

            return false;
        }

        if (entity is Resource)
        {
            if (!entity.Passable)
            {
                return false;
            }
        }
        else if (entity is Npc)
        {
            return CanNpcCombat(entity, spell != null && spell.Combat.Friendly) || entity == this;
        }
        else if (entity is Player player)
        {
            var friendly = spell != null && spell.Combat.Friendly;
            if (friendly && IsAllyOf(player))
            {
                return true;
            }

            if (!friendly && !IsAllyOf(player))
            {
                return true;
            }

            return false;
        }

        return true;
    }

    public override void KilledEntity(Entity entity)
    {
        PetOwner?.KilledEntity(entity);
    }

    public override void TryAttack(Entity target)
    {
        if (target.IsDisposed)
        {
            return;
        }

        if (!CanAttack(target, null))
        {
            return;
        }

        if (!IsOneBlockAway(target))
        {
            return;
        }

        if (!IsFacingTarget(target))
        {
            return;
        }

        if (Options.Instance.Combat.EnableAdvancedCombat && PetOwner == null &&
            (Descriptor.IsBoss || Descriptor.AdvancedTelegraphEnabled) && !IsAttacking &&
            target is Player warnedPlayer && target.MapId == MapId &&
            target.MapInstanceId == MapInstanceId)
        {
            BeginAdvancedTelegraph(warnedPlayer);
            return;
        }

        var deadAnimations = new List<KeyValuePair<Guid, Direction>>();
        var aliveAnimations = new List<KeyValuePair<Guid, Direction>>();

        //We were forcing at LEAST 1hp base damage.. but then you can't have guards that won't hurt the player.
        //https://www.ascensiongamedev.com/community/bug_tracker/intersect/npc-set-at-0-attack-damage-still-damages-player-by-1-initially-r915/
        if (IsAttacking)
        {
            return;
        }

        if (Descriptor.AttackAnimation != null)
        {
            PacketSender.SendAnimationToProximity(
                Descriptor.AttackAnimationId, -1, Guid.Empty, target.MapId, (byte)target.X, (byte)target.Y,
                Dir, target.MapInstanceId
            );
        }

        base.TryAttack(
            target, Descriptor.Damage, (DamageType)Descriptor.DamageType, (Stat)Descriptor.ScalingStat, Descriptor.Scaling,
            Descriptor.CritChance, Descriptor.CritMultiplier, deadAnimations, aliveAnimations
        );

        PacketSender.SendEntityAttack(this, CalculateAttackTime());
    }

    public bool CanNpcCombat(Entity enemy, bool friendly = false)
    {
        if (PetOwner != null)
            return enemy is Npc npc && (friendly ? npc.PetOwner == PetOwner : CanTarget(npc));

        if (enemy is Npc { PetOwner: { } owner } pet)
            return friendly ? IsAllyOf(owner) : pet.Target == this && !IsAllyOf(owner);

        //Check for NpcVsNpc Combat, both must be enabled and the attacker must have it as an enemy or attack all types of npc.
        if (!friendly)
        {
            if (enemy != null && enemy is Npc enemyNpc && Descriptor != null)
            {
                if (enemyNpc.Descriptor.NpcVsNpcEnabled == false)
                {
                    return false;
                }

                if (Descriptor.AttackAllies && enemyNpc.Descriptor == Descriptor)
                {
                    return true;
                }

                for (var i = 0; i < Descriptor.AggroList.Count; i++)
                {
                    if (NPCDescriptor.Get(Descriptor.AggroList[i]) == enemyNpc.Descriptor)
                    {
                        return true;
                    }
                }

                return false;
            }

            if (enemy is Player)
            {
                return true;
            }
        }
        else if (enemy is Npc enemyNpc && Descriptor != null && enemyNpc.Descriptor == Descriptor && Descriptor.AttackAllies == false)
        {
            return true;
        }
        else if (enemy is Player)
        {
            return false;
        }

        return false;
    }

    private static bool PredicateStunnedOrSleeping(Status status)
    {
        switch (status?.Type)
        {
            case SpellEffect.Sleep:
            case SpellEffect.Stun:
                return true;

            case SpellEffect.Silence:
            case SpellEffect.None:
            case SpellEffect.Snare:
            case SpellEffect.Blind:
            case SpellEffect.Stealth:
            case SpellEffect.Transform:
            case SpellEffect.Cleanse:
            case SpellEffect.Invulnerable:
            case SpellEffect.Shield:
            case SpellEffect.OnHit:
            case SpellEffect.Taunt:
            case null:
                return false;

            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    private static bool PredicateUnableToCastSpells(Status status)
    {
        switch (status?.Type)
        {
            case SpellEffect.Silence:
            case SpellEffect.Sleep:
            case SpellEffect.Stun:
                return true;

            case SpellEffect.None:
            case SpellEffect.Snare:
            case SpellEffect.Blind:
            case SpellEffect.Stealth:
            case SpellEffect.Transform:
            case SpellEffect.Cleanse:
            case SpellEffect.Invulnerable:
            case SpellEffect.Shield:
            case SpellEffect.OnHit:
            case SpellEffect.Taunt:
            case null:
                return false;

            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    protected override bool IgnoresNpcAvoid => false;

    /// <inheritdoc />
    public override bool CanMoveInDirection(
        Direction direction,
        out MovementBlockerType blockerType,
        out EntityType entityType
    )
    {
        entityType = default;

        if (PetOwner == null && CombatMovement == (byte)NpcMovement.Static)
        {
            blockerType = MovementBlockerType.MapAttribute;
            return false;
        }

        if (
            !base.CanMoveInDirection(direction, out blockerType, out entityType)
            && blockerType == MovementBlockerType.Entity
            && Options.Instance.Npc.IntangibleDuringReset
        )
        {
            if (mResetting)
            {
                blockerType = MovementBlockerType.NotBlocked;
            }
        }

        if ((blockerType != MovementBlockerType.NotBlocked && blockerType != MovementBlockerType.Slide) ||
            !IsFleeing() ||
            !Options.Instance.Npc.AllowResetRadius)
        {
            return blockerType == MovementBlockerType.NotBlocked;
        }

        var yOffset = 0;
        var xOffset = 0;
        var tile = new TileHelper(MapId, X, Y);
        switch (direction)
        {
            case Direction.Up:
                yOffset--;
                break;

            case Direction.Down:
                yOffset++;
                break;

            case Direction.Left:
                xOffset--;
                break;

            case Direction.Right:
                xOffset++;
                break;

            case Direction.UpLeft:
                yOffset--;
                xOffset--;
                break;

            case Direction.UpRight:
                yOffset--;
                xOffset++;
                break;

            case Direction.DownLeft:
                yOffset++;
                xOffset--;
                break;

            case Direction.DownRight:
                yOffset++;
                xOffset++;
                break;

            case Direction.None:
            default:
                break;
        }

        // ReSharper disable once InvertIf
        if (tile.Translate(xOffset, yOffset))
        {
            // If this would move us past our reset radius then we cannot move.
            var dist = GetDistanceBetween(
                AggroCenterMap,
                tile.GetMap(),
                AggroCenterX,
                tile.GetX(),
                AggroCenterY,
                tile.GetY()
            );

            // ReSharper disable once InvertIf
            if (dist > Math.Max(Options.Instance.Npc.ResetRadius, Descriptor.ResetRadius))
            {
                blockerType = MovementBlockerType.MapAttribute;
                return false;
            }
        }

        return blockerType == MovementBlockerType.NotBlocked;
    }

    private void TryCastSpells()
    {
        var target = Target;

        if (target == null)
        {
            return;
        }

        // Check if NPC is stunned/sleeping
        if (IsStunnedOrSleeping)
        {
            return;
        }

        //Check if NPC is casting a spell
        if (IsCasting)
        {
            return; //can't move while casting
        }

        if (CastFreq >= Timing.Global.Milliseconds)
        {
            return;
        }

        // Check if the NPC is able to cast spells
        if (IsUnableToCastSpells)
        {
            return;
        }

        if (Descriptor.Spells is not { Count: > 0 })
        {
            return;
        }

        // NPCs with no overrides and pets retain their original random-casting behavior.
        // Only opted-in ordinary NPCs use independent per-slot cooldowns.
        var independentSpells = PetOwner == null && Descriptor.HasIndividualSpellFrequencies;
        int spellIndex;
        if (PetOwner == null)
        {
            var slotCount = Math.Min(Spells.Count, Descriptor.Spells.Count);
            if (slotCount == 0)
            {
                return;
            }

            if (independentSpells)
            {
                if (_nextIndividualSpellCastAt.Length != slotCount)
                {
                    Array.Resize(ref _nextIndividualSpellCastAt, slotCount);
                }

                var availableSlots = Enumerable.Range(0, slotCount)
                    .Where(index => _nextIndividualSpellCastAt[index] <= Timing.Global.Milliseconds)
                    .ToArray();
                if (availableSlots.Length == 0)
                {
                    return;
                }

                spellIndex = availableSlots[Randomization.Next(0, availableSlots.Length)];
            }
            else
            {
                spellIndex = Randomization.Next(0, Spells.Count);
            }
        }
        else
        {
            var eligibleSpellSlots = Enumerable.Range(
                    0, Math.Min(Spells.Count, Descriptor.Spells.Count)
                )
                .Where(index => Descriptor.GetPetSpellRequiredLevel(index) <= Level)
                .ToArray();

            if (eligibleSpellSlots.Length == 0)
            {
                return;
            }

            spellIndex = eligibleSpellSlots[Randomization.Next(0, eligibleSpellSlots.Length)];
        }

        var spellId = Descriptor.Spells[spellIndex];
        if (!SpellDescriptor.TryGet(spellId, out var spellBase))
        {
            return;
        }

        if (spellBase.Combat == null)
        {
            ApplicationContext.Context.Value?.Logger.LogWarning($"Combat data missing for {spellBase.Id}.");
        }

        //TODO: try cast spell to find out hidden targets?
        // if (target.HasStatusEffect(SpellEffect.Stealth) /* && spellBase.Combat.TargetType != SpellTargetType.AoE*/)
        // {
        //     return;
        // }

        // Check if we are even allowed to cast this spell.
        if (!CanCastSpell(spellBase, target, true, SoftRetargetOnSelfCast, out _))
        {
            return;
        }

        var targetType = spellBase.Combat?.TargetType ?? SpellTargetType.Single;
        var projectileBase = spellBase.Combat?.Projectile;

        if (spellBase.SpellType == SpellType.CombatSpell &&
            targetType == SpellTargetType.Projectile &&
            projectileBase != null &&
            InRangeOf(target, projectileBase.Range))
        {
            var dirToEnemy = DirectionToTarget(target);
            if (dirToEnemy != Dir)
            {
                if (LastRandomMove >= Timing.Global.Milliseconds)
                {
                    return;
                }

                //Face the target -- next frame fire -- then go on with life
                ChangeDir(dirToEnemy); // Gotta get dir to enemy
                LastRandomMove = Timing.Global.Milliseconds + Randomization.Next(1000, 3000);

                return;
            }
        }

        CastTime = Timing.Global.Milliseconds + spellBase.CastDuration;

        if ((spellBase.Combat?.Friendly ?? false) && spellBase.SpellType != SpellType.WarpTo)
        {
            CastTarget = this;
        }
        else
        {
            CastTarget = target;
        }

        // Phase 5: only eligible hostile, non-splash single-target combat spells
        // gain a server-authoritative dodgeable warning. Native AoE and
        // projectiles intentionally continue through their existing paths.
        CastTime = BeginAdvancedSpellTelegraph(spellBase, CastTarget, CastTime);

        if (independentSpells)
        {
            var intervalMs = Descriptor.GetSpellCastIntervalMs(spellIndex);
            _nextIndividualSpellCastAt[spellIndex] = Timing.Global.Milliseconds + intervalMs;
            // Avoid casting several ready spells in the same server tick. Each
            // spell's actual interval is independent of this brief global gap.
            CastFreq = Timing.Global.Milliseconds + Math.Clamp(intervalMs / 4, 500, 1000);
        }
        else
        {
        switch (Descriptor.SpellFrequency)
        {
            case 0:
                CastFreq = Timing.Global.Milliseconds + 30000;

                break;

            case 1:
                CastFreq = Timing.Global.Milliseconds + 15000;

                break;

            case 2:
                CastFreq = Timing.Global.Milliseconds + 8000;

                break;

            case 3:
                CastFreq = Timing.Global.Milliseconds + 4000;

                break;

            case 4:
                CastFreq = Timing.Global.Milliseconds + 2000;

                break;
        }

        }

        SpellCastSlot = spellIndex;

        if (spellBase.CastAnimationId != Guid.Empty)
        {
            PacketSender.SendAnimationToProximity(
                spellBase.CastAnimationId,
                1,
                Id,
                MapId,
                0,
                0,
                Dir,
                MapInstanceId,
                AnimationSourceType.SpellCast,
                spellBase.Id
            );

            //Target Type 1 will be global entity
        }

        PacketSender.SendEntityCastTime(this, spellId);
    }

    public bool IsFleeing()
    {
        if (Descriptor.FleeHealthPercentage > 0)
        {
            var fleeHpCutoff = GetMaxVital(Vital.Health) * (Descriptor.FleeHealthPercentage / 100f);
            if (GetVital(Vital.Health) < fleeHpCutoff)
            {
                return true;
            }
        }
        return false;
    }

    internal bool HasLiveInvasionCombatTarget(Entity? target) => target != null &&
        !target.IsDead && !target.IsDisposed && target.MapInstanceId == MapInstanceId &&
        (target is not Player player || player.InGame && !player.HasPendingDeath) &&
        InRangeOf(target, Options.Instance.Map.MapWidth * 2) && CanTarget(target);

    // TODO: Improve NPC movement to be more fluid like a player
    //General Updating
    public override void Update(long timeMs)
    {
        var lockObtained = false;
        try
        {
            Monitor.TryEnter(EntityLock, ref lockObtained);
            if (lockObtained)
            {
                var curMapLink = MapId;
                base.Update(timeMs);
                if (PetOwner != null)
                {
                    UpdatePet(timeMs);
                    return;
                }
                // Resolve the queued strike even if its original target moved away.
                if (ProcessAdvancedTelegraph(timeMs))
                    return;

                if (InvasionSessionId != Guid.Empty && Target != null && !HasLiveInvasionCombatTarget(Target))
                    AssignTarget(null);
                var tempTarget = Target;

                foreach (var status in CachedStatuses)
                {
                    if (status.Type is SpellEffect.Stun or SpellEffect.Sleep)
                    {
                        return;
                    }
                }

                var invasionNpc = InvasionSessionId != Guid.Empty;
                var fleeing = !invasionNpc && IsFleeing();

                if (MoveTimer < Timing.Global.Milliseconds)
                {
                    var targetMap = Guid.Empty;
                    var targetX = 0;
                    var targetY = 0;
                    var targetZ = 0;

                    if (tempTarget != null && (tempTarget.IsDead || !InRangeOf(tempTarget, Options.Instance.Map.MapWidth * 2) || !CanTarget(tempTarget)))
                    {
                        _ = TryFindNewTarget(Timing.Global.Milliseconds, tempTarget.Id, !CanTarget(tempTarget));
                        tempTarget = Target;
                    }

                    //TODO Clear Damage Map if out of combat (target is null and combat timer is to the point that regen has started)
                    if (InvasionSessionId == Guid.Empty &&
                        tempTarget != null &&
                        (!_boardingCombatant && Options.Instance.Npc.ResetIfCombatTimerExceeded && Timing.Global.Milliseconds > CombatTimer))
                    {
                        if (CheckForResetLocation(true))
                        {
                            if (Target != tempTarget)
                            {
                                PacketSender.SendNpcAggressionToProximity(this);
                            }

                            return;
                        }
                    }

                    // Are we resetting? If so, regenerate completely!
                    if (mResetting)
                    {
                        var distance = GetDistanceTo(AggroCenterMap, AggroCenterX, AggroCenterY);
                        // Have we reached our destination? If so, clear it.
                        if (distance < 1)
                        {
                            ResetAggroCenter(out targetMap);
                        }

                        Reset(Options.Instance.Npc.ContinuouslyResetVitalsAndStatuses);
                        tempTarget = Target;

                        if (distance != mResetDistance)
                        {
                            mResetDistance = distance;
                        }
                        else
                        {
                            // Something is fishy here.. We appear to be stuck in a reset loop?
                            // Give it a few more attempts and reset the NPC's center if we're stuck!
                            mResetCounter++;
                            if (mResetCounter > mResetMax)
                            {
                                ResetAggroCenter(out targetMap);
                                mResetCounter = 0;
                                mResetDistance = 0;
                            }
                        }
                    }

                    // Tactical ranged/caster movement can intentionally hold,
                    // retreat or strafe instead of always pathing into melee range.
                    var tacticalMovementHandled = false;
                    if (tempTarget != null &&
                        !tempTarget.IsDead &&
                        CanTarget(tempTarget) &&
                        !mResetting &&
                        !fleeing &&
                        Descriptor.SmartCombatMovement)
                    {
                        tacticalMovementHandled =
                            TryHandleTacticalCombatMovement(tempTarget, timeMs);
                    }

                    //Check if there is a target, if so, run their ass down.
                    if (tempTarget != null && CanTarget(tempTarget))
                    {
                        if (!tacticalMovementHandled &&
                            !tempTarget.IsDead &&
                            CanAttack(tempTarget, null))
                        {
                            targetMap = tempTarget.MapId;
                            targetX = tempTarget.X;
                            targetY = tempTarget.Y;
                            targetZ = tempTarget.Z;
                        }
                    }
                    else //Find a target if able
                    {
                        // Check if attack on sight or have other npc's to target
                        TryFindNewTarget(timeMs);
                        tempTarget = Target;
                    }

                    // Invasion NPCs do not use their descriptor's idle movement while the
                    // invasion is active. If they have no combat target, advance toward the
                    // next map/tile waypoint on the invasion route instead.
                    if (targetMap == Guid.Empty && invasionNpc)
                    {
                        if (InvasionNavigation.TryGetWaypoint(this, out var invasionMap, out var invasionX, out var invasionY))
                        {
                            targetMap = invasionMap;
                            targetX = invasionX;
                            targetY = invasionY;
                            targetZ = 0;
                        }
                        else
                        {
                            mPathFinder.SetTarget(null);
                        }
                    }

                    if (targetMap != Guid.Empty)
                    {
                        //Check if target map is on one of the surrounding maps, if not then we are not even going to look.
                        if (targetMap != MapId)
                        {
                            var found = false;
                            foreach (var map in MapController.Get(MapId).SurroundingMaps)
                            {
                                if (map.Id == targetMap)
                                {
                                    found = true;
                                    break;
                                }
                            }
                            if (!found)
                            {
                                targetMap = Guid.Empty;
                            }
                        }
                    }

                    if (targetMap != Guid.Empty)
                    {
                        if (mPathFinder.GetTarget() != null)
                        {
                            if (targetMap != mPathFinder.GetTarget().TargetMapId ||
                                targetX != mPathFinder.GetTarget().TargetX ||
                                targetY != mPathFinder.GetTarget().TargetY)
                            {
                                mPathFinder.SetTarget(null);
                            }
                        }

                        if (mPathFinder.GetTarget() == null)
                        {
                            mPathFinder.SetTarget(new PathfinderTarget(targetMap, targetX, targetY, targetZ));

                            if (tempTarget != null && tempTarget != Target)
                            {
                                tempTarget = Target;
                            }
                        }

                    }

                    if (mPathFinder.GetTarget() != null &&
                        (invasionNpc || CombatMovement != (int)NpcMovement.Static))
                    {
                        TryCastSpells();
                        // TODO: Make resetting mobs actually return to their starting location.
                        var pathTarget = mPathFinder.GetTarget();
                        var invasionCrossingMap =
                            invasionNpc &&
                            pathTarget.TargetMapId != MapId;

                        if ((!mResetting &&
                             (invasionCrossingMap ||
                              !IsOneBlockAway(
                                  pathTarget.TargetMapId,
                                  pathTarget.TargetX,
                                  pathTarget.TargetY,
                                  pathTarget.TargetZ
                              ))) ||
                            (mResetting && GetDistanceTo(AggroCenterMap, AggroCenterX, AggroCenterY) != 0)
                        )
                        {
                            var pathFinderResult = mPathFinder.Update(timeMs);
                            switch (pathFinderResult.Type)
                            {
                                case PathfinderResultType.Success:
                                    var nextPathDirection = mPathFinder.GetMove();
                                    if (nextPathDirection > Direction.None)
                                    {
                                        if (!fleeing &&
                                            Descriptor.SmartCombatMovement &&
                                            tempTarget != null &&
                                            tempTarget.MapId == MapId &&
                                            ResolveCombatMovementMode() == NpcCombatMovementMode.Melee &&
                                            GetDistanceTo(tempTarget) <= 3)
                                        {
                                            var approachDirection =
                                                ChooseTacticalCombatDirection(
                                                    tempTarget,
                                                    1,
                                                    false,
                                                    nextPathDirection
                                                );

                                            if (approachDirection > Direction.None)
                                            {
                                                nextPathDirection = approachDirection;
                                            }
                                        }

                                        if (fleeing && tempTarget != null)
                                        {
                                            nextPathDirection = ChooseFleeMovementDirection(
                                                nextPathDirection,
                                                tempTarget
                                            );
                                        }

                                        if (CanMoveInDirection(nextPathDirection, out var blockerType, out var blockingEntityType, out var blockingEntity) || blockerType == MovementBlockerType.Slide)
                                        {
                                            //check if NPC is snared or stunned
                                            // ReSharper disable once LoopCanBeConvertedToQuery
                                            foreach (var status in CachedStatuses)
                                            {
                                                // ReSharper disable once MergeIntoLogicalPattern
                                                if (status.Type == SpellEffect.Stun ||
                                                    status.Type == SpellEffect.Snare ||
                                                    status.Type == SpellEffect.Sleep)
                                                {
                                                    return;
                                                }
                                            }

                                            Move(nextPathDirection, null);
                                            _lastSmartMoveDirection = nextPathDirection;
                                        }
                                        else
                                        {
                                            var blockerAttacked = false;
                                            if (!fleeing && blockerType == MovementBlockerType.Entity &&
                                                blockingEntityType == EntityType.Player)
                                            {
                                                if (!(blockingEntity?.IsDisposed ?? true))
                                                {
                                                    if (CanAttack(blockingEntity, default))
                                                    {
                                                        var blockingEntityName = blockingEntity?.Name ?? "Unknown Blocking Entity";
                                                        var targetName = Target?.Name ?? "Unknown Target";
                                                        ApplicationContext.Context.Value?.Logger.LogDebug($"Trying to attack {blockingEntityName} because they're blocking the path to {targetName}");
                                                        ChangeDir(nextPathDirection);
                                                        TryAttack(blockingEntity);
                                                        blockerAttacked = true;
                                                    }
                                                }
                                            }

                                            if (!blockerAttacked)
                                            {
                                                // Invasion navigation always needs the local detour helper.
                                                // Invaders can cross several maps toward a destructible objective;
                                                // falling back to legacy PathFailed-only behavior can leave them
                                                // retrying the same blocked waypoint forever. Normal NPCs still
                                                // keep SmartCombatMovement strictly opt-in.
                                                if (invasionNpc || Descriptor.SmartCombatMovement)
                                                {
                                                    var detourDirection = ChooseSmartMovementDirection(
                                                        nextPathDirection,
                                                        pathTarget,
                                                        fleeing ? tempTarget : null,
                                                        fleeing
                                                    );

                                                    if (detourDirection > Direction.None &&
                                                        detourDirection != nextPathDirection)
                                                    {
                                                        Move(detourDirection, null);
                                                        _lastSmartMoveDirection = detourDirection;
                                                    }
                                                    else
                                                    {
                                                        mPathFinder.PathFailed(timeMs);
                                                    }
                                                }
                                                else
                                                {
                                                    // Smart combat movement is opt-in. When disabled,
                                                    // preserve Intersect's legacy pathfinder behavior.
                                                    mPathFinder.PathFailed(timeMs);
                                                }
                                            }
                                        }

                                        // Are we resetting?
                                        if (mResetting)
                                        {
                                            // Have we reached our destination? If so, clear it.
                                            if (GetDistanceTo(AggroCenterMap, AggroCenterX, AggroCenterY) == 0)
                                            {
                                                targetMap = Guid.Empty;

                                                // Reset our aggro center so we can get "pulled" again.
                                                AggroCenterMap = null;
                                                AggroCenterX = 0;
                                                AggroCenterY = 0;
                                                AggroCenterZ = 0;
                                                mPathFinder?.SetTarget(null);
                                                mResetting = false;
                                            }
                                        }
                                    }
                                    break;

                                case PathfinderResultType.OutOfRange:
                                case PathfinderResultType.NoPathToTarget:
                                    targetMap = Guid.Empty;
                                    if (invasionNpc)
                                    {
                                        mPathFinder.SetTarget(null);
                                        LastRandomMove = timeMs + 250;
                                    }
                                    else
                                    {
                                        TryFindNewTarget(timeMs, tempTarget?.Id ?? Guid.Empty, true);
                                        tempTarget = Target;
                                    }
                                    break;

                                case PathfinderResultType.Failure:
                                    targetMap = Guid.Empty;
                                    if (invasionNpc)
                                    {
                                        mPathFinder.SetTarget(null);
                                        LastRandomMove = timeMs + 250;
                                    }
                                    else
                                    {
                                        TryFindNewTarget(timeMs, tempTarget?.Id ?? Guid.Empty, true);
                                        tempTarget = Target;
                                    }
                                    break;

                                case PathfinderResultType.Wait:
                                    targetMap = Guid.Empty;
                                    break;

                                default:
                                    throw new ArgumentOutOfRangeException();
                            }
                        }
                        else
                        {
                            var fleed = false;
                            if (tempTarget != null && fleeing)
                            {
                                var dir = ChooseFleeMovementDirection(
                                    DirectionToTarget(tempTarget),
                                    tempTarget
                                );

                                if (dir > Direction.None &&
                                    (CanMoveInDirection(dir, out var blockerType, out _) ||
                                     blockerType == MovementBlockerType.Slide))
                                {
                                    //check if NPC is snared or stunned
                                    foreach (var status in CachedStatuses)
                                    {
                                        if (status.Type == SpellEffect.Stun ||
                                            status.Type == SpellEffect.Snare ||
                                            status.Type == SpellEffect.Sleep)
                                        {
                                            return;
                                        }
                                    }

                                    Move(dir, null);
                                    _lastSmartMoveDirection = dir;
                                    fleed = true;
                                }
                            }

                            if (!fleed)
                            {
                                if (tempTarget != null)
                                {
                                    if (Dir != DirectionToTarget(tempTarget) && DirectionToTarget(tempTarget) != Direction.None)
                                    {
                                        ChangeDir(DirectionToTarget(tempTarget));
                                    }
                                    else
                                    {
                                        if (tempTarget.IsDisposed)
                                        {
                                            TryFindNewTarget(timeMs);
                                            tempTarget = Target;
                                        }
                                        else
                                        {
                                            if (CanAttack(tempTarget, null))
                                            {
                                                TryAttack(tempTarget);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (!invasionNpc)
                    {
                        CheckForResetLocation();

                        // A tactical combat decision already handled this movement tick.
                        // Do not fall through into idle roaming/turning after Hold Position,
                        // ranged spacing, caster spacing, or kiting logic.
                        if (!tacticalMovementHandled)
                        {
                            if (targetMap != Guid.Empty || LastRandomMove >= Timing.Global.Milliseconds || IsCasting)
                            {
                                return;
                            }

                            switch (CombatMovement)
                            {
                                case (int)NpcMovement.StandStill:
                                    LastRandomMove = Timing.Global.Milliseconds + Randomization.Next(1000, 3000);
                                    return;
                                case (int)NpcMovement.TurnRandomly:
                                    ChangeDir(Randomization.NextDirection());
                                    LastRandomMove = Timing.Global.Milliseconds + Randomization.Next(1000, 3000);
                                    return;
                                case (int)NpcMovement.MoveRandomly:
                                    MoveRandomly();
                                    break;
                            }
                        }

                        if (fleeing)
                        {
                            LastRandomMove = Timing.Global.Milliseconds + (long)GetMovementTime();
                        }
                    }
                }

                //If we switched maps, lets update the maps
                if (curMapLink != MapId)
                {
                    if (curMapLink == Guid.Empty)
                    {
                        if (MapController.TryGetInstanceFromMap(curMapLink, MapInstanceId, out var instance))
                        {
                            instance.RemoveEntity(this);
                        }
                    }

                    if (MapId != Guid.Empty)
                    {
                        if (MapController.TryGetInstanceFromMap(MapId, MapInstanceId, out var instance))
                        {
                            instance.AddEntity(this);
                        }
                    }
                }
            }
        }
        finally
        {
            if (lockObtained)
            {
                Monitor.Exit(EntityLock);
            }
        }
    }

    private bool TryHandleTacticalCombatMovement(Entity target, long timeMs)
    {
        if (target.MapId != MapId ||
            target.MapInstanceId != MapInstanceId ||
            CombatMovement == (byte)NpcMovement.Static)
        {
            return ResolveCombatMovementMode() == NpcCombatMovementMode.HoldPosition;
        }

        var mode = ResolveCombatMovementMode();
        if (mode == NpcCombatMovementMode.Melee)
        {
            return false;
        }

        var distance = GetDistanceTo(target);
        if (distance == 9999)
        {
            return false;
        }

        var preferredRange = ResolvePreferredCombatRange(mode);
        var minRange = mode == NpcCombatMovementMode.Kite
            ? Math.Max(2, preferredRange)
            : Math.Max(2, preferredRange - 1);
        var maxRange = mode == NpcCombatMovementMode.Kite
            ? preferredRange + 1
            : preferredRange + 1;

        if (mode == NpcCombatMovementMode.HoldPosition)
        {
            mPathFinder.SetTarget(null);
            FaceCombatTarget(target);
            TryCastSpells();

            if (IsOneBlockAway(target) && CanAttack(target, null))
            {
                TryAttack(target);
            }

            return true;
        }

        // Too close: immediately create room. This is the key difference from
        // legacy behavior where every NPC blindly collapsed into melee range.
        if (distance < minRange)
        {
            mPathFinder.SetTarget(null);
            TryCastSpells();

            if (timeMs >= _nextTacticalReposition)
            {
                var retreat = ChooseTacticalCombatDirection(
                    target,
                    preferredRange,
                    true,
                    OppositeDirection(DirectionToTarget(target))
                );

                if (TrySmartCombatMove(retreat))
                {
                    _nextTacticalReposition =
                        timeMs + (Descriptor.IsBoss ? 650 : 350);
                }
                else
                {
                    FaceCombatTarget(target);
                    _nextTacticalReposition = timeMs + 250;
                }
            }

            return true;
        }

        // Inside the preferred band: stop chasing, face/cast and occasionally
        // strafe to avoid forming a motionless pile around the same player.
        if (distance <= maxRange)
        {
            mPathFinder.SetTarget(null);
            FaceCombatTarget(target);
            TryCastSpells();

            if (IsOneBlockAway(target) && CanAttack(target, null))
            {
                TryAttack(target);
            }

            if (timeMs >= _nextTacticalReposition)
            {
                var shouldStrafe =
                    mode == NpcCombatMovementMode.Kite ||
                    Randomization.Next(0, 100) < (Descriptor.IsBoss ? 20 : 35);

                if (shouldStrafe)
                {
                    var strafe = ChooseTacticalCombatDirection(
                        target,
                        preferredRange,
                        false,
                        Direction.None
                    );

                    _ = TrySmartCombatMove(strafe);
                }

                _nextTacticalReposition =
                    timeMs + Randomization.Next(
                        Descriptor.IsBoss ? 900 : 600,
                        Descriptor.IsBoss ? 1600 : 1200
                    );
            }

            return true;
        }

        // Too far away: let the normal pathfinder close the distance. It will
        // be interrupted automatically as soon as the NPC enters its range band.
        return false;
    }

    private NpcCombatMovementMode ResolveCombatMovementMode()
    {
        var configured = Enum.IsDefined(
            typeof(NpcCombatMovementMode),
            Descriptor.CombatMovementMode
        )
            ? (NpcCombatMovementMode)Descriptor.CombatMovementMode
            : NpcCombatMovementMode.Auto;

        if (_boardingCombatant && configured == NpcCombatMovementMode.HoldPosition)
            return NpcCombatMovementMode.Melee;

        if (configured != NpcCombatMovementMode.Auto)
        {
            return configured;
        }

        var hasHostileCombatSpell = false;
        var hasProjectileSpell = false;
        var longestCastRange = 0;

        foreach (var spellId in Descriptor.Spells)
        {
            var spell = SpellDescriptor.Get(spellId);
            if (spell?.Combat == null ||
                spell.SpellType != SpellType.CombatSpell ||
                spell.Combat.Friendly)
            {
                continue;
            }

            hasHostileCombatSpell = true;
            longestCastRange = Math.Max(
                longestCastRange,
                spell.Combat.CastRange
            );

            if (spell.Combat.Projectile != null)
            {
                hasProjectileSpell = true;
                longestCastRange = Math.Max(
                    longestCastRange,
                    spell.Combat.Projectile.Range
                );
            }
        }

        if (hasProjectileSpell)
        {
            return NpcCombatMovementMode.Ranged;
        }

        if (hasHostileCombatSpell && longestCastRange >= 2)
        {
            return NpcCombatMovementMode.Caster;
        }

        return NpcCombatMovementMode.Melee;
    }

    private int ResolvePreferredCombatRange(NpcCombatMovementMode mode)
    {
        if (Descriptor.PreferredCombatRange > 0)
        {
            return Math.Clamp(Descriptor.PreferredCombatRange, 1, 20);
        }

        var inferredRange = 0;
        foreach (var spellId in Descriptor.Spells)
        {
            var spell = SpellDescriptor.Get(spellId);
            if (spell?.Combat == null ||
                spell.SpellType != SpellType.CombatSpell ||
                spell.Combat.Friendly)
            {
                continue;
            }

            inferredRange = Math.Max(inferredRange, spell.Combat.CastRange);
            if (spell.Combat.Projectile != null)
            {
                inferredRange = Math.Max(
                    inferredRange,
                    spell.Combat.Projectile.Range
                );
            }
        }

        var preferred = mode switch
        {
            NpcCombatMovementMode.Melee => 1,
            NpcCombatMovementMode.Ranged => Math.Clamp(inferredRange, 3, 8),
            NpcCombatMovementMode.Caster => Math.Clamp(inferredRange, 3, 7),
            NpcCombatMovementMode.Kite => Math.Clamp(inferredRange, 4, 9),
            NpcCombatMovementMode.HoldPosition => Math.Max(1, inferredRange),
            _ => Math.Clamp(inferredRange, 1, 8),
        };

        // Bosses should feel deliberate rather than standing directly on top of
        // players. Explicit designer ranges are never modified.
        if (Descriptor.IsBoss &&
            mode is NpcCombatMovementMode.Ranged or
                NpcCombatMovementMode.Caster or
                NpcCombatMovementMode.Kite)
        {
            preferred = Math.Min(10, preferred + 1);
        }

        return preferred;
    }

    private bool TrySmartCombatMove(Direction direction)
    {
        if (direction <= Direction.None)
        {
            return false;
        }

        if (!CanMoveInDirection(
                direction,
                out var blockerType,
                out _,
                out _
            ) &&
            blockerType != MovementBlockerType.Slide)
        {
            return false;
        }

        foreach (var status in CachedStatuses)
        {
            if (status.Type is SpellEffect.Stun or SpellEffect.Snare or SpellEffect.Sleep)
            {
                return false;
            }
        }

        Move(direction, null);
        _lastSmartMoveDirection = direction;
        return true;
    }

    private void FaceCombatTarget(Entity target)
    {
        var direction = DirectionToTarget(target);
        if (direction > Direction.None && direction != Dir)
        {
            ChangeDir(direction);
        }
    }

    private Direction ChooseTacticalCombatDirection(
        Entity target,
        int preferredRange,
        bool retreatOnly,
        Direction preferredDirection
    )
    {
        var currentDistance = GetDistanceTo(target);
        var bestDirection = Direction.None;
        var bestScore = double.MinValue;

        foreach (var candidate in SmartMoveDirections)
        {
            if (!CanMoveInDirection(
                    candidate,
                    out var blockerType,
                    out _,
                    out _
                ) &&
                blockerType != MovementBlockerType.Slide)
            {
                continue;
            }

            var (dx, dy) = DirectionOffset(candidate);
            var projectedX = X + dx;
            var projectedY = Y + dy;

            var projectedDistance = Math.Max(
                Math.Abs(projectedX - target.X),
                Math.Abs(projectedY - target.Y)
            );

            if (retreatOnly && projectedDistance <= currentDistance)
            {
                continue;
            }

            var score =
                120d -
                Math.Abs(projectedDistance - preferredRange) * 35d;

            if (candidate == preferredDirection)
            {
                score += 24;
            }

            if (candidate == Dir)
            {
                score += 8;
            }

            if (candidate == _lastSmartMoveDirection)
            {
                score += 6;
            }

            if (candidate == OppositeDirection(_lastSmartMoveDirection))
            {
                score -= 15;
            }

            // Strongly discourage choosing a tile already crowded by NPCs
            // fighting the same target. This naturally distributes melee mobs
            // and gives ranged/caster NPCs their own firing positions.
            score -= GetCombatCrowding(projectedX, projectedY, target) * 45d;
            score += Randomization.Next(0, 8);

            if (score > bestScore)
            {
                bestScore = score;
                bestDirection = candidate;
            }
        }

        return bestDirection;
    }

    private int GetCombatCrowding(int x, int y, Entity target)
    {
        if (!MapController.TryGetInstanceFromMap(
                MapId,
                MapInstanceId,
                out var instance
            ))
        {
            return 0;
        }

        var crowding = 0;
        foreach (var entity in instance.GetEntities(true))
        {
            if (entity is not Npc npc ||
                npc == this ||
                npc.IsDead ||
                npc.MapId != MapId)
            {
                continue;
            }

            var dx = Math.Abs(npc.X - x);
            var dy = Math.Abs(npc.Y - y);
            if (Math.Max(dx, dy) > 1)
            {
                continue;
            }

            crowding += npc.Target == target ? 2 : 1;
        }

        return crowding;
    }

    private void MoveRandomly()
    {
        if (!Descriptor.SmartCombatMovement)
        {
            MoveRandomlyLegacy();
            return;
        }

        EnsureRoamHome();

        if (_randomMoveRange <= 0)
        {
            var preferred = Dir > Direction.None
                ? Dir
                : Randomization.NextDirection();

            var direction = ChooseSmartRoamDirection(preferred);
            if (direction <= Direction.None)
            {
                LastRandomMove =
                    Timing.Global.Milliseconds + Randomization.Next(600, 1400);
                return;
            }

            Dir = direction;
            _randomMoveRange = (byte)Math.Clamp(
                Randomization.Next(2, Math.Max(4, Descriptor.SightRange + 2)),
                2,
                12
            );

            // A short think/pause before starting the next coherent movement
            // burst makes idle NPCs look intentional instead of jittery.
            LastRandomMove =
                Timing.Global.Milliseconds + Randomization.Next(450, 1100);
            return;
        }

        var nextDirection = ChooseSmartRoamDirection(Dir);
        if (nextDirection <= Direction.None)
        {
            _randomMoveRange = 0;
            LastRandomMove =
                Timing.Global.Milliseconds + Randomization.Next(500, 1200);
            return;
        }

        foreach (var status in CachedStatuses)
        {
            if (status.Type is SpellEffect.Stun or SpellEffect.Snare or SpellEffect.Sleep)
            {
                return;
            }
        }

        Dir = nextDirection;
        Move(nextDirection, null);
        _lastSmartMoveDirection = nextDirection;
        LastRandomMove = Timing.Global.Milliseconds + (long)GetMovementTime();
        _randomMoveRange--;

        // Occasionally end a walking burst naturally instead of changing to a
        // random direction mid-step. This removes the common zig-zag look.
        if (_randomMoveRange > 0 && Randomization.Next(0, 100) < 12)
        {
            _randomMoveRange = 0;
            LastRandomMove += Randomization.Next(350, 900);
        }
    }

    private void MoveRandomlyLegacy()
    {
        if (_randomMoveRange <= 0)
        {
            Dir = Randomization.NextDirection();
            LastRandomMove = Timing.Global.Milliseconds + Randomization.Next(1000, 2000);
            _randomMoveRange =
                (byte)Randomization.Next(
                    0,
                    Descriptor.SightRange + Randomization.Next(0, 3)
                );
        }
        else if (CanMoveInDirection(Dir))
        {
            foreach (var status in CachedStatuses)
            {
                if (status.Type is SpellEffect.Stun or SpellEffect.Snare or SpellEffect.Sleep)
                {
                    return;
                }
            }

            Move(Dir, null);
            LastRandomMove = Timing.Global.Milliseconds + (long)GetMovementTime();

            if (_randomMoveRange <= Randomization.Next(0, 3))
            {
                Dir = Randomization.NextDirection();
            }

            _randomMoveRange--;
        }
        else
        {
            Dir = Randomization.NextDirection();
        }
    }

    private Direction ChooseFleeMovementDirection(
        Direction towardTarget,
        Entity target
    )
    {
        if (Descriptor.SmartCombatMovement)
        {
            return ChooseSmartMovementDirection(
                OppositeDirection(towardTarget),
                null,
                target,
                true
            );
        }

        // Keep the original Intersect flee behavior when smart movement is off.
        // This is intentionally separate from tactical combat AI.
        return LegacyFleeDirection(towardTarget);
    }

    private static Direction LegacyFleeDirection(Direction direction)
    {
        return direction switch
        {
            Direction.Up => Direction.Down,
            Direction.Down => Direction.Up,
            Direction.Left => Direction.Right,
            Direction.Right => Direction.Left,
            Direction.UpLeft => Direction.UpRight,
            Direction.UpRight => Direction.UpLeft,
            Direction.DownRight => Direction.DownLeft,
            Direction.DownLeft => Direction.DownRight,
            _ => direction,
        };
    }

    private void EnsureRoamHome()
    {
        if (_roamHomeInitialized)
        {
            return;
        }

        _roamHomeMapId = MapId;
        _roamHomeX = X;
        _roamHomeY = Y;
        _roamHomeInitialized = true;
    }

    private Direction ChooseSmartRoamDirection(Direction preferred)
    {
        var bestDirection = Direction.None;
        var bestScore = double.MinValue;
        var roamRadius = Math.Clamp(Math.Max(2, Descriptor.SightRange), 2, 12);
        var distanceFromHome =
            _roamHomeMapId == MapId
                ? Math.Max(Math.Abs(X - _roamHomeX), Math.Abs(Y - _roamHomeY))
                : 0;

        foreach (var candidate in SmartMoveDirections)
        {
            if (!CanMoveInDirection(candidate, out var blockerType, out _) &&
                blockerType != MovementBlockerType.Slide)
            {
                continue;
            }

            var score = Randomization.Next(0, 8);

            if (candidate == preferred)
            {
                score += 45;
            }

            if (candidate == Dir)
            {
                score += 25;
            }

            if (candidate == _lastSmartMoveDirection)
            {
                score += 20;
            }

            if (candidate == OppositeDirection(_lastSmartMoveDirection))
            {
                score -= 35;
            }

            var (dx, dy) = DirectionOffset(candidate);
            var projectedX = X + dx;
            var projectedY = Y + dy;

            if (_roamHomeMapId == MapId)
            {
                var projectedDistance = Math.Max(
                    Math.Abs(projectedX - _roamHomeX),
                    Math.Abs(projectedY - _roamHomeY)
                );

                // Once outside the idle roam radius, returning toward home
                // dominates the random/inertia score.
                if (distanceFromHome >= roamRadius)
                {
                    score += (distanceFromHome - projectedDistance) * 100;
                }
                else
                {
                    // Softly discourage drifting to the edge of the allowed
                    // roaming area while still permitting natural wandering.
                    score -= projectedDistance * 2;
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestDirection = candidate;
            }
        }

        return bestDirection;
    }

    private Direction ChooseSmartMovementDirection(
        Direction preferred,
        PathfinderTarget? pathTarget,
        Entity? avoidTarget,
        bool fleeing
    )
    {
        var bestDirection = Direction.None;
        var bestScore = double.MinValue;

        foreach (var candidate in SmartMoveDirections)
        {
            if (!CanMoveInDirection(
                    candidate,
                    out var blockerType,
                    out _,
                    out _
                ) &&
                blockerType != MovementBlockerType.Slide)
            {
                continue;
            }

            var score = (double)Randomization.Next(0, 5);

            if (candidate == preferred)
            {
                score += 35;
            }

            if (candidate == Dir)
            {
                score += 12;
            }

            if (candidate == _lastSmartMoveDirection)
            {
                score += 10;
            }

            if (candidate == OppositeDirection(_lastSmartMoveDirection))
            {
                score -= 20;
            }

            var (dx, dy) = DirectionOffset(candidate);
            var projectedX = X + dx;
            var projectedY = Y + dy;

            if (avoidTarget != null)
            {
                score -= GetCombatCrowding(
                    projectedX,
                    projectedY,
                    avoidTarget
                ) * 25d;
            }

            if (fleeing &&
                avoidTarget != null &&
                avoidTarget.MapId == MapId)
            {
                var distanceX = projectedX - avoidTarget.X;
                var distanceY = projectedY - avoidTarget.Y;
                score += (distanceX * distanceX + distanceY * distanceY) * 8;
            }
            else if (pathTarget != null &&
                     pathTarget.TargetMapId == MapId)
            {
                var distanceX = projectedX - pathTarget.TargetX;
                var distanceY = projectedY - pathTarget.TargetY;

                // Lower squared distance is better. Using a strong weight means
                // the detour still progresses toward the target when possible.
                score -= (distanceX * distanceX + distanceY * distanceY) * 8;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestDirection = candidate;
            }
        }

        return bestDirection;
    }

    private static Direction OppositeDirection(Direction direction)
    {
        return direction switch
        {
            Direction.Up => Direction.Down,
            Direction.Down => Direction.Up,
            Direction.Left => Direction.Right,
            Direction.Right => Direction.Left,
            Direction.UpLeft => Direction.DownRight,
            Direction.UpRight => Direction.DownLeft,
            Direction.DownRight => Direction.UpLeft,
            Direction.DownLeft => Direction.UpRight,
            _ => Direction.None,
        };
    }

    private static (int X, int Y) DirectionOffset(Direction direction)
    {
        return direction switch
        {
            Direction.Up => (0, -1),
            Direction.Down => (0, 1),
            Direction.Left => (-1, 0),
            Direction.Right => (1, 0),
            Direction.UpLeft => (-1, -1),
            Direction.UpRight => (1, -1),
            Direction.DownRight => (1, 1),
            Direction.DownLeft => (-1, 1),
            _ => (0, 0),
        };
    }

    /// <summary>
    /// Resets the NPCs position to be "pulled" from
    /// </summary>
    /// <param name="targetMap">For referencing the map that the enemy's target WAS on before a reset.</param>
    private void ResetAggroCenter(out Guid targetMap)
    {
        targetMap = Guid.Empty;

        // Reset our aggro center so we can get "pulled" again.
        AggroCenterMap = null;
        AggroCenterX = 0;
        AggroCenterY = 0;
        AggroCenterZ = 0;
        mPathFinder?.SetTarget(null);
        mResetting = false;
    }

    private bool CheckForResetLocation(bool forceDistance = false)
    {
        if (_boardingCombatant) return false;

        // Check if we've moved out of our range we're allowed to move from after being "aggro'd" by something.
        // If so, remove target and move back to the origin point.
        if (Options.Instance.Npc.AllowResetRadius && AggroCenterMap != null && (GetDistanceTo(AggroCenterMap, AggroCenterX, AggroCenterY) > Math.Max(Options.Instance.Npc.ResetRadius, Math.Min(Descriptor.ResetRadius, Math.Max(Options.Instance.Map.MapWidth, Options.Instance.Map.MapHeight))) || forceDistance))
        {
            Reset(Options.Instance.Npc.ResetVitalsAndStatuses);

            mResetCounter = 0;
            mResetDistance = 0;

            // Try and move back to where we came from before we started chasing something.
            mResetting = true;
            mPathFinder.SetTarget(new PathfinderTarget(AggroCenterMap.Id, AggroCenterX, AggroCenterY, AggroCenterZ));
            return true;
        }
        return false;
    }

    private void Reset(bool resetVitals, bool clearLocation = false)
    {
        // Remove our target.
        RemoveTarget();

        DamageMap.Clear();
        LootMap.Clear();
        LootMapCache = Array.Empty<Guid>();

        if (clearLocation)
        {
            mPathFinder.SetTarget(null);
            AggroCenterMap = null;
            AggroCenterX = 0;
            AggroCenterY = 0;
            AggroCenterZ = 0;
        }

        // Reset our vitals and statusses when configured.
        if (resetVitals)
        {
            Statuses.Clear();
            CachedStatuses = Statuses.Values.ToArray();
            DamageOverTimeEffects.Clear();
            CachedDamageOverTimeEffects = DamageOverTimeEffects.Values.ToArray();
            for (var v = 0; v < Enum.GetValues<Vital>().Length; v++)
            {
                RestoreVital((Vital)v);
            }
        }
    }

    // Completely resets an Npc to full health and its spawnpoint if it's current chasing something.
    public override void Reset()
    {
        if (AggroCenterMap != null)
        {
            Warp(AggroCenterMap.Id, AggroCenterX, AggroCenterY);
        }

        Reset(true, true);
    }

    public override void NotifySwarm(Entity attacker)
    {
        if (MapController.TryGetInstanceFromMap(MapId, MapInstanceId, out var instance))
        {
            foreach (var en in instance.GetEntities(true))
            {
                if (en is Npc npc)
                {
                    if (npc.Target == null && npc.Descriptor == Descriptor && npc.Descriptor.Swarm)
                    {
                        if (npc.InRangeOf(attacker, npc.Descriptor.SightRange))
                        {
                            npc.AssignTarget(attacker);
                        }
                    }
                }
            }
        }
    }

    public bool CanPlayerAttack(Player en)
    {
        //Check to see if the npc is a friend/protector...
        if (_boardingCombatant)
            return en.InGame && !en.IsDead && !en.HasPendingDeath && en.MapInstanceId == MapInstanceId;

        if (IsAllyOf(en))
        {
            return false;
        }

        //If not then check and see if player meets the conditions to attack the npc...
        if (Descriptor.PlayerCanAttackConditions.Lists.Count == 0 ||
            Conditions.MeetsConditionLists(Descriptor.PlayerCanAttackConditions, en, null))
        {
            return true;
        }

        return false;
    }

    public override bool IsAllyOf(Entity otherEntity)
    {
        if (_boardingCombatant && otherEntity is Player) return false;
        if (PetOwner is { } owner)
            return otherEntity switch
            {
                Player player => owner.IsAllyOf(player),
                Npc { PetOwner: { } otherOwner } => owner == otherOwner,
                Npc npc => npc.IsAllyOf(owner),
                _ => base.IsAllyOf(otherEntity)
            };
        if (otherEntity is Npc { PetOwner: { } petOwner })
            return IsAllyOf(petOwner);

        switch (otherEntity)
        {
            case Npc otherNpc:
                if (!Descriptor.NpcVsNpcEnabled && !otherNpc.Descriptor.NpcVsNpcEnabled)
                {
                    return true;
                }

                return !otherNpc.CanNpcCombat(this);
            case Player otherPlayer:
                var conditionLists = Descriptor.PlayerFriendConditions;
                if ((conditionLists?.Count ?? 0) == 0)
                {
                    return false;
                }

                return Conditions.MeetsConditionLists(conditionLists, otherPlayer, null);
            default:
                return base.IsAllyOf(otherEntity);
        }
    }

    public bool ShouldAttackPlayerOnSight(Player en)
    {
        if (_boardingCombatant)
            return en.InGame && !en.IsDead && !en.HasPendingDeath && en.MapInstanceId == MapInstanceId;

        if (IsAllyOf(en))
        {
            return false;
        }

        if (Descriptor.Aggressive)
        {
            if (Descriptor.AttackOnSightConditions.Lists.Count > 0 &&
                Conditions.MeetsConditionLists(Descriptor.AttackOnSightConditions, en, null))
            {
                return false;
            }

            return true;
        }
        else
        {
            if (Descriptor.AttackOnSightConditions.Lists.Count > 0 &&
                Conditions.MeetsConditionLists(Descriptor.AttackOnSightConditions, en, null))
            {
                return true;
            }
        }

        return false;
    }

    public bool TryFindNewTarget(long timeMs, Guid avoidId = new(), bool ignoreTimer = false, Entity attackedBy = null)
    {
        if (!ignoreTimer && FindTargetWaitTime > timeMs)
        {
            return false;
        }

        // Are we resetting? If so, do not allow for a new target.
        var pathTarget = mPathFinder?.GetTarget();
        if (AggroCenterMap != null && pathTarget != null &&
            pathTarget.TargetMapId == AggroCenterMap.Id && pathTarget.TargetX == AggroCenterX && pathTarget.TargetY == AggroCenterY)
        {
            if (!Options.Instance.Npc.AllowEngagingWhileResetting || attackedBy == null || attackedBy.GetDistanceTo(AggroCenterMap, AggroCenterX, AggroCenterY) > Math.Max(Options.Instance.Npc.ResetRadius, Descriptor.ResetRadius))
            {
                return false;
            }

            //We're resetting and just got attacked, and we allow reengagement.. let's stop resetting and fight!
            mPathFinder?.SetTarget(null);
            mResetting = false;
            AssignTarget(attackedBy);
            return true;
        }

        var possibleTargets = new List<Entity>();
        var closestRange = Range + 1; //If the range is out of range we didn't find anything.
        var closestIndex = -1;
        var highestDmgIndex = -1;

        if (DamageMap.Count > 0)
        {
            // Go through all of our potential targets in order of damage done as instructed and select the first matching one.
            long highestDamage = 0;
            foreach (var en in DamageMap.ToArray())
            {
                // Are we supposed to avoid this one?
                if (en.Key.Id == avoidId)
                {
                    continue;
                }

                // Is this entry dead?, if so skip it.
                if (en.Key.IsDead || InvasionSessionId != Guid.Empty && !HasLiveInvasionCombatTarget(en.Key))
                {
                    continue;
                }

                // Is this entity on our instance anymore? If not skip it, but don't remove it in case they come back and need item drop determined
                if (en.Key.MapInstanceId != MapInstanceId)
                {
                    continue;
                }

                // Are we at a valid distance? (9999 means not on this map or somehow null!)
                if (GetDistanceTo(en.Key) != 9999)
                {
                    possibleTargets.Add(en.Key);

                    // Do we have the highest damage?
                    if (en.Value > highestDamage)
                    {
                        highestDmgIndex = possibleTargets.Count - 1;
                        highestDamage = en.Value;
                    }

                }
            }
        }

        // Scan for nearby targets
        foreach (var instance in MapController.GetSurroundingMapInstances(MapId, MapInstanceId, true))
        {
            foreach (var entity in instance.GetCachedEntities())
            {
                if (entity != null && !entity.IsDead && entity != this && entity.Id != avoidId &&
                    (InvasionSessionId == Guid.Empty || HasLiveInvasionCombatTarget(entity)))
                {
                    //TODO Check if NPC is allowed to attack player with new conditions
                    if (entity is Player player)
                    {
                        // Are we aggressive towards this player or have they hit us?
                        if (ShouldAttackPlayerOnSight(player) || (DamageMap.ContainsKey(entity) && entity.MapInstanceId == MapInstanceId))
                        {
                            var dist = GetDistanceTo(entity);
                            if (dist <= Range && dist < closestRange)
                            {
                                possibleTargets.Add(entity);
                                closestIndex = possibleTargets.Count - 1;
                                closestRange = dist;
                            }
                        }
                    }
                    else if (entity is Npc npc)
                    {
                        if (Descriptor.Aggressive && Descriptor.AggroList.Contains(npc.Descriptor.Id))
                        {
                            var dist = GetDistanceTo(entity);
                            if (dist <= Range && dist < closestRange)
                            {
                                possibleTargets.Add(entity);
                                closestIndex = possibleTargets.Count - 1;
                                closestRange = dist;
                            }
                        }
                    }
                }
            }
        }

        // Assign our target if we've found one!
        if (Descriptor.FocusHighestDamageDealer && highestDmgIndex != -1)
        {
            // We're focussed on whoever has the most threat! o7
            AssignTarget(possibleTargets[highestDmgIndex]);
        }
        else if (Target != null && possibleTargets.Count > 0)
        {
            // Time to randomize who we target.. Since we don't actively care who we attack!
            // 10% chance to just go for someone else.
            if (Randomization.Next(1, 101) > 90)
            {
                if (possibleTargets.Count > 1)
                {
                    var target = Randomization.Next(0, possibleTargets.Count - 1);
                    AssignTarget(possibleTargets[target]);
                }
                else
                {
                    AssignTarget(possibleTargets[0]);
                }
            }
        }
        else if (Target == null && (_boardingCombatant || Descriptor.Aggressive) && closestIndex != -1)
        {
            // Aggressively attack closest person!
            AssignTarget(possibleTargets[closestIndex]);
        }
        else if (possibleTargets.Count > 0)
        {
            // Not aggressive but no target, so just try and attack SOMEONE on the damage table!
            if (possibleTargets.Count > 1)
            {
                var target = Randomization.Next(0, possibleTargets.Count - 1);
                AssignTarget(possibleTargets[target]);
            }
            else
            {
                AssignTarget(possibleTargets[0]);
            }
        }
        else
        {
            // ??? What the frick is going on here?
            // We can't find a valid target somehow, keep it up a few times and reset if this keeps failing!
            mTargetFailCounter += 1;
            if (mTargetFailCounter > mTargetFailMax)
            {
                CheckForResetLocation(true);
            }

            AssignTarget(null);
        }

        FindTargetWaitTime = timeMs + FindTargetDelay;
        return Target != null;
    }

    public override void ProcessRegen()
    {
        if (Descriptor == null)
        {
            return;
        }

        foreach (Vital vital in Enum.GetValues(typeof(Vital)))
        {
            if (!Enum.IsDefined(vital))
            {
                continue;
            }

            var vitalId = (int)vital;
            var vitalValue = GetVital(vital);
            var maxVitalValue = GetMaxVital(vital);
            if (vitalValue >= maxVitalValue)
            {
                continue;
            }

            var vitalRegenRate = Descriptor.VitalRegen[vitalId] / 100f;
            var regenValue = (long)Math.Max(1, maxVitalValue * vitalRegenRate) *
                             Math.Abs(Math.Sign(vitalRegenRate));

            AddVital(vital, regenValue);
        }
    }

    public override void Warp(Guid newMapId,
        float newX,
        float newY,
        Direction newDir,
        bool adminWarp = false,
        int zOverride = 0,
        bool mapSave = false,
        bool fromWarpEvent = false,
        MapInstanceType? mapInstanceType = null,
        bool fromLogin = false,
        bool forceInstanceChange = false)
    {
        if (!MapController.TryGetInstanceFromMap(newMapId, MapInstanceId, out var map))
        {
            return;
        }

        X = (int)newX;
        Y = (int)newY;
        Z = zOverride;
        Dir = newDir;

        _roamHomeInitialized = false;
        _randomMoveRange = 0;
        _lastSmartMoveDirection = Direction.None;
        _nextTacticalReposition = 0;
        if (newMapId != MapId)
        {
            if (MapController.TryGetInstanceFromMap(MapId, MapInstanceId, out var oldMap))
            {
                oldMap.RemoveEntity(this);
            }

            PacketSender.SendEntityLeave(this);
            MapId = newMapId;
            PacketSender.SendEntityDataToProximity(this);
            PacketSender.SendEntityPositionToAll(this);
        }
        else
        {
            PacketSender.SendEntityPositionToAll(this);
            PacketSender.SendEntityStats(this);
        }
    }

    /// <summary>
    /// Determines the aggression of this NPC towards a player.
    /// </summary>
    /// <param name="player">The player to check the relationship with.</param>
    /// <returns>The NPC's aggression towards the player.</returns>
    public NpcAggression GetAggression(Player player)
    {
        if (this.Target != null)
        {
            return NpcAggression.Aggressive;
        }

        var ally = IsAllyOf(player);
        var attackOnSight = ShouldAttackPlayerOnSight(player);
        var canPlayerAttack = CanPlayerAttack(player);

        if (ally && !canPlayerAttack)
        {
            return NpcAggression.Guard;
        }

        if (attackOnSight)
        {
            return NpcAggression.AttackOnSight;
        }

        if (!ally && !attackOnSight && canPlayerAttack)
        {
            return NpcAggression.AttackWhenAttacked;
        }

        if (!ally && !attackOnSight && !canPlayerAttack)
        {
            return NpcAggression.Neutral;
        }

        return NpcAggression.Neutral;
    }

    public override EntityPacket EntityPacket(EntityPacket packet = null, Player forPlayer = null)
    {
        if (packet == null)
        {
            packet = new NpcEntityPacket();
        }

        packet = base.EntityPacket(packet, forPlayer);

        var pkt = (NpcEntityPacket)packet;
        pkt.Aggression = GetAggression(forPlayer);
        pkt.NpcId = Descriptor?.Id ?? Guid.Empty;
        if(PetOwner is {} owner && owner.PetCollection.OwnedPets.TryGetValue(pkt.NpcId,out var pet) &&
            Intersect.Server.RoyalStylist.RoyalStylistRuntime.Current.PetDecorations.FirstOrDefault(decoration=>decoration.Id==pet.DecorationId) is {} decoration)
            pkt.PetDecorationJson=Newtonsoft.Json.JsonConvert.SerializeObject(decoration);

        return pkt;
    }

    protected override EntityItemSource? AsItemSource()
    {
        return new EntityItemSource
        {
            EntityType = GetEntityType(),
            EntityReference = new WeakReference<IEntity>(this),
            Id = this.Descriptor.Id
        };
    }

}
