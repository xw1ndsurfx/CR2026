using System.Collections.Concurrent;
using Intersect.Core;
using Intersect.Enums;
using Intersect.Framework.Core;
using Intersect.Framework.Core.Achievements;
using Intersect.Framework.Core.GameObjects.Conditions.ConditionMetadata;
using Intersect.Framework.Core.GameObjects.Events;
using Intersect.Framework.Core.WorldEvents.Invasions;
using Intersect.Network.Packets.WorldEvents;
using Intersect.Server.Achievements;
using Intersect.Server.Entities;
using Intersect.Server.Dungeons;
using Intersect.Server.Maps;
using Intersect.Server.Networking;
using Intersect.Utilities;
using Microsoft.Extensions.Logging;

namespace Intersect.Server.WorldEvents.Invasions;

internal static partial class InvasionRuntime
{
    private readonly record struct ScalingSnapshot(
        bool Enabled,
        int PlayerCount,
        int AverageLevel,
        int TargetLevel,
        double PopulationHealthMultiplier
    );

    private readonly record struct PendingStart(
        InvasionDefinition Definition,
        long StartAtMs
    );

    private sealed class DefenseTarget
    {
        public Guid Id { get; init; }
        public Guid MapId { get; init; }
        public int X { get; init; }
        public int Y { get; init; }
        public string Name { get; init; } = "";
        public int MaxHealth { get; init; }
        public int Health { get; set; }
    }
    private sealed class Session
    {
        public required InvasionDefinition Definition { get; init; }
        public Guid SessionId { get; } = Guid.NewGuid();
        public long StartedAtUnixMilliseconds { get; init; }
        public int WaveIndex { get; set; } = -1;
        public Guid TargetMapId { get; init; }
        public Guid TargetEventId { get; init; }
        public int TargetX { get; init; }
        public int TargetY { get; init; }
        public string TargetName { get; init; } = "Defense Objective";
        public required List<DefenseTarget> Objectives { get; init; }
        public int ObjectiveHealth => (int)Math.Min(int.MaxValue, Objectives.Sum(t => (long)t.Health));
        public int ObjectiveMaxHealth => (int)Math.Min(int.MaxValue, Objectives.Sum(t => (long)t.MaxHealth));
        public long NextWaveAtMs { get; set; }
        public long LastStatusAtMs { get; set; }
        public ConcurrentDictionary<Guid, byte> Participants { get; } = [];
        public ConcurrentDictionary<Guid, long> ContributionDamage { get; } = [];
        public ConcurrentDictionary<Guid, long> ContributionHealing { get; } = [];
        public Dictionary<Guid, Npc> ActiveNpcs { get; } = [];
        public Dictionary<Guid, long> NextObjectiveHitAt { get; } = [];
        public HashSet<Guid> CombatMapIds = [];
        public bool Completed { get; set; }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, Session> Sessions = [];
    private static readonly ConcurrentDictionary<Guid, Session> SessionsById = [];
    private static readonly Dictionary<Guid, string> LastScheduleKeys = [];
    private static readonly Dictionary<(Guid InvasionId, int MinutesBefore), string> LastReminderKeys = [];
    private static readonly Dictionary<Guid, string> LastCinematicKeys = [];
    private static readonly Dictionary<Guid, PendingStart> PendingStarts = [];
    private sealed record Prelude(InvasionDefinition Definition, long ScheduledAt, long EnvironmentAt, long LastBroadcastAt);
    private static readonly Dictionary<Guid, Prelude> Preludes = [];
    private static readonly ConcurrentDictionary<Guid, byte> PreparingInvasions = [];
    private static long _nextScheduleCheckAt;

    internal static bool MatchesCondition(Player player, InvasionCondition condition)
    {
        var mode = condition.Mode;
        var id = condition.InvasionId;
        var amount = Math.Max(1, condition.Amount);
        var sessions = SessionsById.Values.Where(s => !s.Completed && (id == Guid.Empty || s.Definition.Id == id));
        return mode switch
        {
            InvasionConditionMode.Active => sessions.Any(),
            InvasionConditionMode.Preparing => id == Guid.Empty ? !PreparingInvasions.IsEmpty : PreparingInvasions.ContainsKey(id),
            InvasionConditionMode.PlayerParticipating => sessions.Any(s => s.Participants.ContainsKey(player.Id)),
            InvasionConditionMode.WaveAtLeast => sessions.Any(s => s.WaveIndex + 1 >= amount),
            InvasionConditionMode.VictoriesAtLeast => InvasionProgressRuntime.Get(player, id, InvasionProgressMetric.Victories) >= amount,
            InvasionConditionMode.ParticipationsAtLeast => InvasionProgressRuntime.Get(player, id, InvasionProgressMetric.Participations) >= amount,
            InvasionConditionMode.WavesClearedAtLeast => InvasionProgressRuntime.Get(player, id, InvasionProgressMetric.WavesCleared) >= amount,
            InvasionConditionMode.DefeatsAtLeast => InvasionProgressRuntime.Get(player, id, InvasionProgressMetric.Defeats) >= amount,
            _ => false,
        };
    }

    // Queries can run while a player lock is held. Do not acquire the simulation
    // gate here: wave/result progression takes that gate before a player lock.
    internal static bool IsActiveOnMap(Guid mapId) =>
        SessionsById.Values.Any(session =>
            !session.Completed &&
            (session.Objectives.Any(t => t.MapId == mapId) ||
             session.Definition.Waves.Any(wave => wave.Spawns.Any(spawn => spawn.SpawnMapId == mapId))));

    internal static void Update(long nowMs)
    {
        lock (Gate)
        {
            foreach (var pending in PendingStarts.ToArray())
            {
                if (nowMs < pending.Value.StartAtMs)
                {
                    if (pending.Value.StartAtMs - nowMs <= 300_000 && !PreparingInvasions.ContainsKey(pending.Key))
                        BroadcastPrelude(pending.Value.Definition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    continue;
                }

                PendingStarts.Remove(pending.Key);
                if (!Sessions.ContainsKey(pending.Key))
                    Start(pending.Value.Definition, nowMs);
            }

            if (nowMs >= _nextScheduleCheckAt)
            {
                _nextScheduleCheckAt = nowMs + 1_000;
                CheckSchedules(nowMs);
            }

            foreach (var session in Sessions.Values.ToArray())
                UpdateSession(session, nowMs);

            foreach (var finished in Sessions.Where(pair => pair.Value.Completed).Select(pair => pair.Key).ToArray())
            {
                if (Sessions.Remove(finished, out var session))
                    SessionsById.TryRemove(session.SessionId, out _);
            }
            if (nowMs >= _nextSimulationRefreshAt)
            {
                RefreshSimulationMaps();
                _nextSimulationRefreshAt = nowMs + 250;
            }
        }
    }

    internal static bool StartNow(Guid invasionId, out string error)
    {
        lock (Gate)
        {
            var definition = InvasionConfigurationRuntime.Current.Invasions
                .FirstOrDefault(invasion => invasion.Id == invasionId);
            if (definition == null)
            {
                error = "Invasion not found.";
                return false;
            }

            if (Sessions.ContainsKey(definition.Id) || PendingStarts.ContainsKey(definition.Id))
            {
                error = "That invasion is already active or waiting for its cinematic to finish.";
                return false;
            }

            var nowMs = Timing.Global.Milliseconds;
            if (!definition.PreStartCinematicEnabled || definition.PreStartCinematicLeadSeconds <= 300)
                BroadcastPrelude(definition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (TryLaunchCinematic(definition))
            {
                PendingStarts[definition.Id] = new PendingStart(
                    definition,
                    nowMs + definition.PreStartCinematicLeadSeconds * 1_000L
                );
            }
            else
            {
                Start(definition, nowMs);
            }

            error = string.Empty;
            return true;
        }
    }

    internal static void RegisterContribution(Npc npc, Entity attacker, long damage)
    {
        if (npc.InvasionSessionId == Guid.Empty || damage <= 0)
            return;

        if (attacker is not Player player)
            return;

        if (!SessionsById.TryGetValue(npc.InvasionSessionId, out var session) || session.Completed)
            return;

        session.Participants.TryAdd(player.Id, 0);
        session.ContributionDamage.AddOrUpdate(
            player.Id,
            damage,
            (_, current) => current > long.MaxValue - damage ? long.MaxValue : current + damage
        );
    }

    internal static void RegisterHealingContribution(Entity healer, Player healedPlayer, long effectiveHealing)
    {
        if (effectiveHealing <= 0 || healer is not Player healingPlayer ||
            !healingPlayer.InGame || healingPlayer.IsDisposed || !healedPlayer.InGame || healedPlayer.IsDisposed ||
            healingPlayer.MapInstanceId != MapInstance.OverworldInstanceId ||
            healedPlayer.MapInstanceId != MapInstance.OverworldInstanceId || healingPlayer.MapId != healedPlayer.MapId)
            return;

        foreach (var session in SessionsById.Values)
        {
            if (session.Completed || !session.Participants.ContainsKey(healedPlayer.Id))
                continue;

            // A defender can leave for another activity while the invasion continues.
            // Healing there must not create participation in the old encounter.
            var mapId = healedPlayer.MapId;
            if (!session.Objectives.Any(target => target.MapId == mapId) &&
                !session.Definition.Waves.Any(wave => wave.Spawns.Any(spawn => spawn.SpawnMapId == mapId)) &&
                !Volatile.Read(ref session.CombatMapIds).Contains(mapId))
                continue;

            session.Participants.TryAdd(healingPlayer.Id, 0);
            session.ContributionHealing.AddOrUpdate(
                healingPlayer.Id,
                effectiveHealing,
                (_, current) => current > long.MaxValue - effectiveHealing
                    ? long.MaxValue
                    : current + effectiveHealing
            );
        }
    }

    private static void CheckSchedules(long nowMs)
    {
        var now = DateTimeOffset.Now;
        CheckPreludes(now);
        CheckPreInvasionReminders(now);
        CheckPreStartCinematics(now);

        foreach (var definition in InvasionConfigurationRuntime.Current.Invasions)
        {
            if (!definition.Enabled ||
                Sessions.ContainsKey(definition.Id) ||
                PendingStarts.ContainsKey(definition.Id) ||
                !definition.RunsOn(now.DayOfWeek) ||
                now.Hour != definition.StartHour ||
                now.Minute != definition.StartMinute)
                continue;

            var scheduleKey = now.ToString("yyyy-MM-dd-HH-mm");
            if (LastScheduleKeys.TryGetValue(definition.Id, out var last) &&
                string.Equals(last, scheduleKey, StringComparison.Ordinal))
                continue;

            LastScheduleKeys[definition.Id] = scheduleKey;
            Start(definition, nowMs);
        }
    }

    private static void CheckPreStartCinematics(DateTimeOffset now)
    {
        foreach (var definition in InvasionConfigurationRuntime.Current.Invasions)
        {
            if (!definition.Enabled ||
                !definition.PreStartCinematicEnabled ||
                definition.PreStartCinematicEventId == Guid.Empty ||
                Sessions.ContainsKey(definition.Id) ||
                PendingStarts.ContainsKey(definition.Id))
                continue;

            for (var dayOffset = 0; dayOffset <= 1; ++dayOffset)
            {
                var date = now.Date.AddDays(dayOffset);
                var scheduledStart = new DateTimeOffset(
                    date.Year,
                    date.Month,
                    date.Day,
                    definition.StartHour,
                    definition.StartMinute,
                    0,
                    now.Offset
                );

                if (!definition.RunsOn(scheduledStart.DayOfWeek))
                    continue;

                var cinematicAt = scheduledStart.AddSeconds(-definition.PreStartCinematicLeadSeconds);
                if (now < cinematicAt || now >= scheduledStart)
                    continue;

                var scheduleKey = scheduledStart.ToString("yyyy-MM-dd-HH-mm");
                if (LastCinematicKeys.TryGetValue(definition.Id, out var last) &&
                    string.Equals(last, scheduleKey, StringComparison.Ordinal))
                    break;

                LastCinematicKeys[definition.Id] = scheduleKey;
                TryLaunchCinematic(definition);
                break;
            }
        }
    }

    private static bool TryLaunchCinematic(InvasionDefinition definition)
    {
        if (!definition.PreStartCinematicEnabled ||
            definition.PreStartCinematicEventId == Guid.Empty)
            return false;

        var cinematic = EventDescriptor.Get(definition.PreStartCinematicEventId);
        if (cinematic == null || !cinematic.CommonEvent)
        {
            ApplicationContext.Context.Value?.Logger.LogWarning(
                "Invasion {InvasionName} could not launch cinematic event {EventId} because it is missing or is not a Common Event.",
                definition.Name,
                definition.PreStartCinematicEventId
            );
            return false;
        }

        var launched = 0;
        foreach (var player in Player.OnlinePlayers)
        {
            if (player == null || player.IsDisposed)
                continue;

            player.EnqueueStartCommonEvent(cinematic, CommonEventTrigger.None);
            ++launched;
        }

        ApplicationContext.Context.Value?.Logger.LogInformation(
            "Invasion {InvasionName} launched pre-start cinematic {CinematicName} for {PlayerCount} online player(s).",
            definition.Name,
            cinematic.Name,
            launched
        );

        return true;
    }

    private static void CheckPreludes(DateTimeOffset now)
    {
        var wanted = new HashSet<Guid>();
        foreach (var definition in InvasionConfigurationRuntime.Current.Invasions)
        {
            if (Sessions.ContainsKey(definition.Id)) { Preludes.Remove(definition.Id); continue; }
            if (!definition.TryGetPreludeOccurrence(now, out var start)) continue;
            if (LastScheduleKeys.TryGetValue(definition.Id, out var used) && used == start.ToString("yyyy-MM-dd-HH-mm")) continue;
            wanted.Add(definition.Id);
            var environmentAt = start.AddMinutes(-5).ToUnixTimeMilliseconds();
            var nowMs = now.ToUnixTimeMilliseconds();
            if (!Preludes.TryGetValue(definition.Id, out var previous) || previous.ScheduledAt != start.ToUnixTimeMilliseconds() || nowMs - previous.LastBroadcastAt >= 5000)
            {
                Preludes[definition.Id] = new(definition, start.ToUnixTimeMilliseconds(), environmentAt, nowMs);
                // Repeat the state for late joiners; alerts themselves remain once-only.
                BroadcastPrelude(definition, environmentAt);
            }
        }
        foreach (var pair in Preludes.ToArray())
        {
            if (wanted.Contains(pair.Key) || PendingStarts.ContainsKey(pair.Key)) continue;
            if (Sessions.ContainsKey(pair.Key)) { Preludes.Remove(pair.Key); continue; }
            if (now.ToUnixTimeMilliseconds() >= pair.Value.ScheduledAt && now.ToUnixTimeMilliseconds() < pair.Value.ScheduledAt + 60000 &&
                InvasionConfigurationRuntime.Current.Invasions.Any(d => d.Id == pair.Key && d.Enabled)) continue;
            Preludes.Remove(pair.Key);
            PreparingInvasions.TryRemove(pair.Key, out _);
            foreach (var player in Player.OnlinePlayers) player?.SendPacket(new InvasionStatusPacket { InvasionId = pair.Key, Active = false });
        }
    }
    private static void BroadcastPrelude(InvasionDefinition definition, long environmentAt)
    {
        PreparingInvasions[definition.Id] = 0;
        var packet = new InvasionStatusPacket
        {
            Active = true, Prelude = true, InvasionId = definition.Id, Name = definition.Name,
            StartedAtUnixMilliseconds = environmentAt, Music = definition.InvasionMusic,
            NightBrightness = definition.NightBrightness, OverlayAlpha = definition.OverlayAlpha,
            OverlayRed = definition.OverlayRed, OverlayGreen = definition.OverlayGreen, OverlayBlue = definition.OverlayBlue,
            Fog = definition.Fog, FogAlpha = definition.FogAlpha, FogXSpeed = definition.FogXSpeed, FogYSpeed = definition.FogYSpeed,
            EnvironmentOutdoorsOnly = definition.EnvironmentOutdoorsOnly
        };
        foreach (var player in Player.OnlinePlayers) player?.SendPacket(packet);
    }

    private static void CheckPreInvasionReminders(DateTimeOffset now)
    {
        foreach (var definition in InvasionConfigurationRuntime.Current.Invasions)
        {
            if (!definition.Enabled ||
                Sessions.ContainsKey(definition.Id) ||
                PendingStarts.ContainsKey(definition.Id))
                continue;

            CheckReminder(definition, now, 60, definition.Reminder60Enabled, definition.Reminder60Message, definition.Reminder60Sound);
            CheckReminder(definition, now, 30, definition.Reminder30Enabled, definition.Reminder30Message, definition.Reminder30Sound);
            CheckReminder(definition, now, 15, definition.Reminder15Enabled, definition.Reminder15Message, definition.Reminder15Sound);
            CheckReminder(definition, now, 5, definition.Reminder5Enabled, definition.Reminder5Message, definition.Reminder5Sound);
        }
    }

    private static void CheckReminder(
        InvasionDefinition definition,
        DateTimeOffset now,
        int minutesBefore,
        bool enabled,
        string message,
        string sound
    )
    {
        if (!enabled)
            return;

        // Check both today's and tomorrow's occurrence so an invasion shortly after
        // midnight can still announce its 1-hour/30-minute warning the previous day.
        for (var dayOffset = 0; dayOffset <= 1; ++dayOffset)
        {
            var date = now.Date.AddDays(dayOffset);
            var scheduledStart = new DateTimeOffset(
                date.Year,
                date.Month,
                date.Day,
                definition.StartHour,
                definition.StartMinute,
                0,
                now.Offset
            );

            if (!definition.RunsOn(scheduledStart.DayOfWeek))
                continue;

            var reminderAt = scheduledStart.AddMinutes(-minutesBefore);
            if (now < reminderAt || now >= reminderAt.AddMinutes(1))
                continue;

            var scheduleKey = scheduledStart.ToString("yyyy-MM-dd-HH-mm");
            var reminderKey = (definition.Id, minutesBefore);
            if (LastReminderKeys.TryGetValue(reminderKey, out var last) &&
                string.Equals(last, scheduleKey, StringComparison.Ordinal))
                return;

            LastReminderKeys[reminderKey] = scheduleKey;
            BroadcastPreInvasionReminder(definition, scheduledStart, minutesBefore, message, sound);
            return;
        }
    }

    private static void BroadcastPreInvasionReminder(
        InvasionDefinition definition,
        DateTimeOffset scheduledStart,
        int minutesBefore,
        string message,
        string sound
    )
    {
        var (_, _, _, targetName) = ResolveObjective(definition);
        var islandName = MapController.Get(definition.TargetMapId)?.Name ?? "the target island";
        var remaining = minutesBefore == 60 ? "1 hour" : $"{minutesBefore} minutes";

        var text = string.IsNullOrWhiteSpace(message)
            ? $"{definition.Name} will begin in {remaining} near {islandName}."
            : message.Trim();

        text = text
            .Replace("{name}", definition.Name)
            .Replace("{island}", islandName)
            .Replace("{target}", targetName)
            .Replace("{minutes}", minutesBefore.ToString())
            .Replace("{remaining}", remaining)
            .Replace("{time}", scheduledStart.ToString("HH:mm"));

        PacketSender.SendGlobalMsg($"[Invasion] {text}");
        // Earlier reminders announce the invasion without changing the environment.
        var alert = new InvasionAlertPacket
        {
            InvasionId = definition.Id, Name = definition.Name, Message = message,
            MinutesBefore = minutesBefore, Island = islandName, Target = targetName,
            StartTime = scheduledStart.ToString("HH:mm")
        };
        foreach (var player in Player.OnlinePlayers) player?.SendPacket(alert);
        RunReminderCommonEvent(definition, minutesBefore);

        if (string.IsNullOrWhiteSpace(sound))
            return;

        foreach (var player in Player.OnlinePlayers)
        {
            if (player != null)
                PacketSender.SendPlaySound(player, sound.Trim());
        }
    }

    private static void RunReminderCommonEvent(InvasionDefinition definition, int minutesBefore)
    {
        RunInvasionCommonEvent(definition, definition.GetReminderCommonEventId(minutesBefore), $"{minutesBefore}-minute alert");
    }

    private static void RunInvasionCommonEvent(InvasionDefinition definition, Guid eventId, string phase)
    {
        if (eventId == Guid.Empty) return;
        if (EventDescriptor.Get(eventId) is not { CommonEvent: true } commonEvent)
        {
            ApplicationContext.Context.Value?.Logger.LogWarning(
                "Invasion {InvasionName} skipped missing or non-common event {EventId} for {Phase}.",
                definition.Name, eventId, phase);
            return;
        }
        foreach (var player in Player.OnlinePlayers)
            if (player is { IsDisposed: false })
                player.EnqueueStartCommonEvent(commonEvent, CommonEventTrigger.None);
    }

    private static void Start(InvasionDefinition definition, long nowMs)
    {
        PreparingInvasions.TryRemove(definition.Id, out _);
        var (targetMapId, targetX, targetY, targetName) = ResolveObjective(definition);

        var session = new Session
        {
            Definition = definition,
            StartedAtUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            TargetMapId = targetMapId,
            TargetEventId = definition.TargetEventId,
            TargetX = targetX,
            TargetY = targetY,
            TargetName = targetName,
            Objectives = CreateDefenseTargets(definition),
            NextWaveAtMs = nowMs + definition.Waves[0].DelaySeconds * 1_000L,
        };
        Sessions[definition.Id] = session;
        SessionsById[session.SessionId] = session;
        RefreshSimulationMaps();

        BroadcastStatus(session, "Invasion starting...");
        var islandName = MapController.Get(session.TargetMapId)?.Name ?? "the island";
        PacketSender.SendGlobalMsg(
            $"[Invasion] {definition.Name} is attacking {islandName}! Defend {session.TargetName}."
        );
        PacketSender.SendGameAnnouncement(
            $"INVASION: {definition.Name}\nDefend {session.TargetName}!",
            6_000
        );
    }

    private static void UpdateSession(Session session, long nowMs)
    {
        if (session.Completed)
            return;

        foreach (var pair in session.ActiveNpcs.ToArray())
        {
            var npc = pair.Value;
            if (npc == null || npc.IsDead || npc.IsDisposed)
            {
                session.ActiveNpcs.Remove(pair.Key);
                session.NextObjectiveHitAt.Remove(pair.Key);
                continue;
            }

            var objective = AssignDefenseTarget(npc, session);
            if (objective == null || npc.HasLiveInvasionCombatTarget(npc.Target) ||
                npc.MapId != objective.MapId ||
                Math.Abs(npc.X - objective.X) > 1 ||
                Math.Abs(npc.Y - objective.Y) > 1)
                continue;

            if (session.NextObjectiveHitAt.TryGetValue(npc.Id, out var nextHit) && nowMs < nextHit)
                continue;

            session.NextObjectiveHitAt[npc.Id] = nowMs + session.Definition.ObjectiveHitIntervalMs;
            FaceObjective(npc, objective.X, objective.Y);
            PacketSender.SendEntityAttack(
                npc,
                Math.Max(250, session.Definition.ObjectiveHitIntervalMs)
            );

            var damage = Math.Max(1, npc.InvasionObjectiveDamage);
            if (DamageDefenseTarget(session, objective, damage))
            {
                Finish(session, victory: false);
                return;
            }
        }

        if (session.ActiveNpcs.Count == 0)
        {
            if (session.WaveIndex >= session.Definition.Waves.Length - 1 && session.WaveIndex >= 0)
            {
                Finish(session, victory: true);
                return;
            }

            ScheduleNextWave(session, nowMs);

            if (nowMs >= session.NextWaveAtMs)
            {
                SpawnWave(session, session.WaveIndex + 1);
                if (!session.Completed)
                    session.NextWaveAtMs = long.MaxValue;
            }
        }

        if (nowMs - session.LastStatusAtMs >= 1_000)
        {
            session.LastStatusAtMs = nowMs;
            BroadcastStatus(session, string.Empty);
        }
    }

    private static void ScheduleNextWave(Session session, long nowMs)
    {
        // Set the deadline before queuing the event, so subsequent update ticks
        // cannot replay it while the next wave is waiting to spawn.
        if (session.Completed || session.ActiveNpcs.Count != 0 || session.NextWaveAtMs != long.MaxValue ||
            session.WaveIndex < 0 || session.WaveIndex >= session.Definition.Waves.Length - 1)
            return;
        session.NextWaveAtMs = nowMs + session.Definition.Waves[session.WaveIndex + 1].DelaySeconds * 1_000L;
        CreditClearedWave(session);
        RunInvasionCommonEvent(session.Definition, session.Definition.Waves[session.WaveIndex].AfterClearCommonEventId,
            $"after wave {session.WaveIndex + 1}");
    }

    private static void CreditClearedWave(Session session)
    {
        foreach (var id in session.Participants.Keys)
            if (Player.FindOnline(id) is { IsDisposed: false } player)
                InvasionProgressRuntime.Record(player, session.Definition.Id, InvasionProgressMetric.WavesCleared);
    }

    private static void SpawnWave(Session session, int waveIndex)
    {
        if (waveIndex < 0 || waveIndex >= session.Definition.Waves.Length)
            return;

        var wave = session.Definition.Waves[waveIndex];
        session.WaveIndex = waveIndex;
        var spawned = 0;
        var scaling = CaptureScalingSnapshot(session.Definition);

        if (scaling.Enabled)
        {
            ApplicationContext.Context.Value?.Logger.LogInformation(
                "Invasion {InvasionName} wave {Wave} scaling to level {TargetLevel} from average level {AverageLevel} across {PlayerCount} overworld player(s); population HP multiplier {HealthMultiplier:0.##}x.",
                session.Definition.Name,
                waveIndex + 1,
                scaling.TargetLevel,
                scaling.AverageLevel,
                scaling.PlayerCount,
                scaling.PopulationHealthMultiplier
            );
        }

        foreach (var spawn in wave.Spawns)
        {
            var map = GetOrCreateOverworldMap(spawn.SpawnMapId);
            if (map == null)
                continue;

            for (var index = 0; index < spawn.Count; ++index)
            {
                var (x, y) = OffsetSpawn(spawn.X, spawn.Y, index);
                var npc = map.SpawnNpc(
                    (byte)Math.Clamp(x, 0, Options.Instance.Map.MapWidth - 1),
                    (byte)Math.Clamp(y, 0, Options.Instance.Map.MapHeight - 1),
                    Direction.Down,
                    spawn.NpcId,
                    despawnable: true,
                    configure: spawnedNpc => ConfigureInvasionNpc(
                        spawnedNpc,
                        session,
                        spawn,
                        scaling
                    )
                );
                if (npc == null)
                    continue;

                session.ActiveNpcs[npc.Id] = npc;
                ++spawned;
            }
        }

        if (spawned == 0)
        {
            ApplicationContext.Context.Value?.Logger.LogError(
                "Invasion {InvasionName} wave {Wave} could not spawn any NPCs.",
                session.Definition.Name,
                waveIndex + 1
            );
            Finish(session, victory: false, configurationFailure: true);
            return;
        }

        var bossWave = wave.Spawns.Any(spawn => spawn.IsBoss);
        var prefix = bossWave ? "BOSS WAVE" : "WAVE";
        PacketSender.SendGlobalMsg(
            $"[Invasion] {prefix} {waveIndex + 1}/{session.Definition.Waves.Length}: {wave.Name} ({spawned} invaders)"
        );
        PacketSender.SendGameAnnouncement(
            $"{prefix} {waveIndex + 1}/{session.Definition.Waves.Length}\n{wave.Name}",
            bossWave ? 5_000 : 3_500
        );
        BroadcastStatus(session, bossWave ? "Boss wave!" : wave.Name);
    }

    private static ScalingSnapshot CaptureScalingSnapshot(InvasionDefinition definition)
    {
        if (!definition.ScaleNpcToPlayers)
            return default;

        var levels = Player.OnlinePlayersSnapshot()
            .Where(player => player != null && !player.IsDisposed && player.Level > 0 &&
                player.MapInstanceId == MapInstance.OverworldInstanceId &&
                !DungeonRunRuntime.IsPlayerInActiveRun(player))
            .Select(player => player!.Level)
            .ToArray();

        if (levels.Length == 0)
            return default;

        var averageLevel = InvasionBalance.AverageLevel(levels);

        var targetLevel = Math.Clamp(
            averageLevel + definition.ScalingLevelOffset,
            definition.ScalingMinimumLevel,
            definition.ScalingMaximumLevel
        );

        var populationHealthMultiplier =
            InvasionBalance.PopulationHealth(levels.Length, definition.ExtraPlayerHealthPercent);

        return new ScalingSnapshot(
            Enabled: true,
            PlayerCount: levels.Length,
            AverageLevel: averageLevel,
            TargetLevel: targetLevel,
            PopulationHealthMultiplier: populationHealthMultiplier
        );
    }

    private static void ConfigureInvasionNpc(
        Npc npc,
        Session session,
        InvasionSpawnDefinition spawn,
        ScalingSnapshot scaling
    )
    {
        npc.InvasionSessionId = session.SessionId;
        npc.InvasionDefinitionId = session.Definition.Id;
        npc.InvasionBoss = spawn.IsBoss;
        AssignDefenseTarget(npc, session);
        npc.InvasionObjectiveDamage = spawn.ObjectiveDamage;
        npc.InvasionScaledLevel = npc.Level;

        // Disabling level adaptation still keeps the horde's weak individual profile.
        if (!scaling.Enabled)
            scaling = new ScalingSnapshot(true, 0, npc.Level, Math.Max(1, npc.Level), 1d);

        ApplyAdaptiveScaling(npc, session.Definition, spawn.IsBoss, scaling);
    }

    private static void ApplyAdaptiveScaling(
        Npc npc,
        InvasionDefinition definition,
        bool isBoss,
        ScalingSnapshot scaling
    )
    {
        var baseLevel = Math.Max(1, npc.Descriptor.Level);
        var levelRatio = Math.Max(0.01d, (double)scaling.TargetLevel / baseLevel);
        var bossHealthMultiplier = isBoss ? definition.BossHealthPercent / 100d : 1d;
        var healthMultiplier = Math.Min(
            levelRatio * 0.5d,
            InvasionBalance.HealthLimit(scaling.TargetLevel) / Math.Max(1d, npc.Descriptor.MaxVitals[(int)Vital.Health])
        ) * scaling.PopulationHealthMultiplier * bossHealthMultiplier;

        npc.Level = scaling.TargetLevel;
        npc.InvasionScaledLevel = scaling.TargetLevel;
        npc.InvasionScalingPlayerCount = scaling.PlayerCount;
        npc.InvasionHealthMultiplier = healthMultiplier;
        npc.InvasionBaseDamageMultiplier = Math.Min(levelRatio,
            InvasionBalance.DamageLimit(scaling.TargetLevel) / Math.Max(1d, npc.Descriptor.Damage));
        npc.InvasionDamageMultiplier = 0.45d * InvasionBalance.PopulationDamage(scaling.PlayerCount) *
            (isBoss ? definition.BossDamagePercent / 100d : 1d);

        var maxStat = Math.Max(1, Options.Instance.Player.MaxStat);
        for (var statIndex = 0; statIndex < Enum.GetValues<Stat>().Length; ++statIndex)
        {
            var baseStat = Math.Max(0, npc.Descriptor.Stats[statIndex]);
            var scaledStat = (int)Math.Round(
                Math.Min(baseStat * levelRatio * (statIndex == (int)Stat.Speed ? 1d : 0.65d),
                InvasionBalance.StatLimit(scaling.TargetLevel, (Stat)statIndex)),
                MidpointRounding.AwayFromZero
            );
            npc.BaseStats[statIndex] = Math.Clamp(scaledStat, 0, maxStat);
        }

        for (var vitalIndex = 0; vitalIndex < Enum.GetValues<Vital>().Length; ++vitalIndex)
        {
            var multiplier = vitalIndex == (int)Vital.Health
                ? healthMultiplier
                : levelRatio;
            var scaledValue = Math.Max(0d, npc.Descriptor.MaxVitals[vitalIndex] * multiplier);
            var scaledVital = scaledValue >= long.MaxValue
                ? long.MaxValue
                : (long)Math.Round(scaledValue, MidpointRounding.AwayFromZero);

            if (vitalIndex == (int)Vital.Health)
                scaledVital = Math.Max(1, scaledVital);

            npc.SetMaxVital(vitalIndex, scaledVital);
            npc.SetVital(vitalIndex, scaledVital);
        }
    }

    private static void Finish(Session session, bool victory, bool configurationFailure = false)
    {
        if (session.Completed)
            return;

        session.Completed = true;
        foreach (var npc in session.ActiveNpcs.Values.ToArray())
        {
            if (npc == null || npc.IsDead || npc.IsDisposed)
                continue;

            lock (npc.EntityLock)
                npc.Die(false);
        }

        session.ActiveNpcs.Clear();

        if (victory)
        {
            PacketSender.SendGlobalMsg(
                $"[Invasion] {session.Definition.Name} has been defeated! " +
                $"{session.Participants.Count:N0} defender(s) participated."
            );
            PacketSender.SendGameAnnouncement($"INVASION REPELLED\n{session.Definition.Name}", 6_000);
        }
        else
        {
            var reason = configurationFailure
                ? "The invasion could not be started because no configured invaders could spawn."
                : "The objective was destroyed.";
            PacketSender.SendGlobalMsg($"[Invasion] {session.Definition.Name} failed. {reason}");
            var message = string.IsNullOrWhiteSpace(session.Definition.DefeatMessage)
                ? $"INVASION LOST\n{session.Definition.Name}"
                : session.Definition.DefeatMessage.Replace("{name}", session.Definition.Name).Replace("{island}", (MapController.Get(session.Definition.TargetMapId)?.Name ?? "")).Replace("{target}", ResolveObjective(session.Definition).Item4);
            PacketSender.SendGameAnnouncement(message, 6_000);
            if (!configurationFailure)
                PacketSender.SendDataToAllPlayers(new Intersect.Network.Packets.Server.PlaySoundSequencePacket
                { First = session.Definition.DefeatSoundFirst, Second = session.Definition.DefeatSoundSecond });
        }

        var wavesCompleted = Math.Max(0, session.WaveIndex + (victory ? 1 : 0));
        var healingWeight = session.Definition.HealingContributionPercent / 100m;

        decimal ContributionScore(Guid playerId)
        {
            session.ContributionDamage.TryGetValue(playerId, out var damage);
            session.ContributionHealing.TryGetValue(playerId, out var healing);
            return Math.Max(0m, (decimal)damage + (decimal)healing * healingWeight);
        }

        var participantScores = session.Participants.Keys
            .Select(playerId => (PlayerId: playerId, Score: ContributionScore(playerId)))
            .Where(entry => entry.Score > 0)
            .ToArray();

        var totalContribution = participantScores.Aggregate(
            0m,
            (total, entry) => total + entry.Score
        );
        var contributorCount = participantScores.Length;
        var averageContribution = contributorCount > 0
            ? totalContribution / contributorCount
            : 0m;

        foreach (var playerId in session.Participants.Keys)
        {
            var player = Player.FindOnline(playerId);
            if (player == null)
                continue;

            session.ContributionDamage.TryGetValue(playerId, out var contributionDamage);
            session.ContributionHealing.TryGetValue(playerId, out var contributionHealing);
            var contributionScore = ContributionScore(playerId);

            var contributionPercent = totalContribution > 0
                ? (int)Math.Clamp(
                    Math.Round(contributionScore * 100m / totalContribution),
                    0m,
                    100m
                )
                : 0;

            if (!configurationFailure)
            {
                if (victory) InvasionProgressRuntime.Record(player, session.Definition.Id, InvasionProgressMetric.WavesCleared);
                InvasionProgressRuntime.Record(player, session.Definition.Id, InvasionProgressMetric.Participations);
                InvasionProgressRuntime.Record(player, session.Definition.Id, victory ? InvasionProgressMetric.Victories : InvasionProgressMetric.Defeats);
            }

            var rewardPercent = 0;
            var xp = 0L;
            if (victory && !configurationFailure && contributionScore > 0 && averageContribution > 0)
            {
                var rawRewardPercent = Math.Round(
                    contributionScore * 100m / averageContribution
                );
                rewardPercent = (int)Math.Clamp(
                    rawRewardPercent,
                    session.Definition.ParticipationMinimumRewardPercent,
                    session.Definition.ParticipationMaximumRewardPercent
                );

                var reward = (decimal)session.Definition.RewardExperience * rewardPercent / 100m;
                xp = reward >= long.MaxValue
                    ? long.MaxValue
                    : Math.Max(0L, (long)Math.Round(reward));

                if (xp > 0)
                    xp = player.GiveExperienceAward(xp);
            }

            player.SendPacket(
                new InvasionResultPacket
                {
                    InvasionId = session.Definition.Id,
                    Name = session.Definition.Name,
                    Victory = victory,
                    ExperienceAwarded = xp,
                    WavesCompleted = wavesCompleted,
                    WaveCount = session.Definition.Waves.Length,
                    ObjectiveHealthRemaining = session.ObjectiveHealth,
                    ParticipantCount = session.Participants.Count,
                    ContributionDamage = contributionDamage,
                    ContributionHealing = contributionHealing,
                    ContributionPercent = contributionPercent,
                    RewardPercentOfBase = rewardPercent,
                }
            );
        }

        BroadcastInactive(session);
    }

    private static void BroadcastStatus(Session session, string message)
    {
        var waveIndex = Math.Clamp(session.WaveIndex, 0, session.Definition.Waves.Length - 1);
        var boss = session.WaveIndex >= 0 &&
                   session.Definition.Waves[waveIndex].Spawns.Any(spawn => spawn.IsBoss);

        var packet = new InvasionStatusPacket
        {
            Active = true,
            InvasionId = session.Definition.Id,
            Name = session.Definition.Name,
            Wave = Math.Max(0, session.WaveIndex + 1),
            WaveCount = session.Definition.Waves.Length,
            ObjectiveHealth = session.ObjectiveHealth,
            ObjectiveMaxHealth = session.ObjectiveMaxHealth,
            BossWave = boss,
            Message = message,
            StartedAtUnixMilliseconds = session.StartedAtUnixMilliseconds,
            Music = session.Definition.InvasionMusic,
            NightBrightness = session.Definition.NightBrightness,
            OverlayAlpha = session.Definition.OverlayAlpha,
            OverlayRed = session.Definition.OverlayRed,
            OverlayGreen = session.Definition.OverlayGreen,
            OverlayBlue = session.Definition.OverlayBlue,
            Fog = session.Definition.Fog,
            FogAlpha = session.Definition.FogAlpha,
            FogXSpeed = session.Definition.FogXSpeed,
            FogYSpeed = session.Definition.FogYSpeed,
            EnvironmentOutdoorsOnly = session.Definition.EnvironmentOutdoorsOnly,
            Targets = session.Objectives.Select(t => new InvasionTargetStatus { Id = t.Id, Name = t.Name, MapId = t.MapId, X = t.X, Y = t.Y, Health = t.Health, MaxHealth = t.MaxHealth }).ToArray(),
        };

        foreach (var player in Player.OnlinePlayers)
            player?.SendPacket(packet);
    }

    private static void BroadcastInactive(Session session)
    {
        var packet = new InvasionStatusPacket
        {
            Active = false,
            InvasionId = session.Definition.Id,
            Name = session.Definition.Name,
            Wave = Math.Max(0, session.WaveIndex + 1),
            WaveCount = session.Definition.Waves.Length,
            ObjectiveHealth = session.ObjectiveHealth,
            ObjectiveMaxHealth = session.ObjectiveMaxHealth,
        };

        foreach (var player in Player.OnlinePlayers)
            player?.SendPacket(packet);
    }

    private static void FaceObjective(Npc npc, int targetX, int targetY)
    {
        var dx = targetX - npc.X;
        var dy = targetY - npc.Y;
        if (dx == 0 && dy == 0)
            return;

        Direction direction;
        if (Math.Abs(dx) > Math.Abs(dy))
            direction = dx < 0 ? Direction.Left : Direction.Right;
        else
            direction = dy < 0 ? Direction.Up : Direction.Down;

        if (npc.Dir != direction)
            npc.ChangeDir(direction);
    }

    private static List<DefenseTarget> CreateDefenseTargets(InvasionDefinition definition)
    {
        var (map, x, y, name) = ResolveObjective(definition);
        var targets = new List<DefenseTarget> { new() { Id = definition.Id, MapId = map, X = x, Y = y, Name = name, MaxHealth = definition.TargetHealth, Health = definition.TargetHealth } };
        foreach (var target in definition.AdditionalTargets)
        {
            var resolved = ResolveObjective(target.MapId, target.EventId, target.X, target.Y);
            targets.Add(new() { Id = target.Id, MapId = resolved.MapId, X = resolved.X, Y = resolved.Y, Name = string.IsNullOrWhiteSpace(target.Name) ? resolved.Name : target.Name, MaxHealth = target.Health, Health = target.Health });
        }
        return targets;
    }
    private static DefenseTarget? AssignDefenseTarget(Npc npc, Session session)
    {
        var target = session.Objectives.FirstOrDefault(t => t.Health > 0 && t.MapId == npc.InvasionTargetMapId && t.X == npc.InvasionTargetX && t.Y == npc.InvasionTargetY);
        if (target == null)
        {
            var map = MapController.Get(npc.MapId);
            target = session.Objectives.Where(t => t.Health > 0)
                .OrderBy(t => t.MapId == npc.MapId ? 0 : 1)
                .ThenBy(t => { var destination = MapController.Get(t.MapId); return Math.Abs((destination?.MapGridX ?? 0) * Options.Instance.Map.MapWidth + t.X - (map?.MapGridX ?? 0) * Options.Instance.Map.MapWidth - npc.X) + Math.Abs((destination?.MapGridY ?? 0) * Options.Instance.Map.MapHeight + t.Y - (map?.MapGridY ?? 0) * Options.Instance.Map.MapHeight - npc.Y); })
                .FirstOrDefault(t => InvasionNavigation.CanReach(npc.MapId, t.MapId));
            target ??= session.Objectives.FirstOrDefault(t => t.Health > 0);
        }
        if (target != null) { npc.InvasionTargetMapId = target.MapId; npc.InvasionTargetX = target.X; npc.InvasionTargetY = target.Y; }
        return target;
    }
    private static bool DamageDefenseTarget(Session session, DefenseTarget target, int damage)
    {
        target.Health = Math.Max(0, target.Health - Math.Max(0, damage));
        return session.Definition.DefeatOnAnyTargetDestroyed ? session.Objectives.Any(t => t.Health <= 0) : session.Objectives.All(t => t.Health <= 0);
    }

    private static (Guid MapId, int X, int Y, string Name) ResolveObjective(
        InvasionDefinition definition
    )
        => ResolveObjective(definition.TargetMapId, definition.TargetEventId, definition.TargetX, definition.TargetY);

    private static (Guid MapId, int X, int Y, string Name) ResolveObjective(Guid targetMapId, Guid targetEventId, int targetX, int targetY)
    {
        if (targetEventId != Guid.Empty)
        {
            var targetEvent = EventDescriptor.Get(targetEventId);
            if (targetEvent != null &&
                !targetEvent.CommonEvent &&
                targetEvent.MapId == targetMapId &&
                targetEvent.SpawnX >= 0 &&
                targetEvent.SpawnY >= 0)
            {
                return (
                    targetEvent.MapId,
                    targetEvent.SpawnX,
                    targetEvent.SpawnY,
                    string.IsNullOrWhiteSpace(targetEvent.Name) ? "Defense Objective" : targetEvent.Name
                );
            }
        }

        return (
            targetMapId,
            targetX,
            targetY,
            "Defense Objective"
        );
    }

    internal static MapInstance? GetOrCreateOverworldMap(Guid mapId)
    {
        if (MapController.TryGetInstanceFromMap(mapId, MapInstance.OverworldInstanceId, out var existing))
            return existing;

        var controller = MapController.Get(mapId);
        if (controller == null)
            return null;

        if (controller.TryCreateInstance(MapInstance.OverworldInstanceId, out var created, null))
            return created;

        return controller.TryGetInstance(MapInstance.OverworldInstanceId, out existing) ? existing : null;
    }

    private static (int X, int Y) OffsetSpawn(int x, int y, int index)
    {
        if (index == 0)
            return (x, y);

        var offsets = new (int X, int Y)[]
        {
            (1, 0), (-1, 0), (0, 1), (0, -1),
            (1, 1), (-1, 1), (1, -1), (-1, -1),
            (2, 0), (-2, 0), (0, 2), (0, -2),
        };
        var offset = offsets[(index - 1) % offsets.Length];
        var ring = 1 + (index - 1) / offsets.Length;
        return (x + offset.X * ring, y + offset.Y * ring);
    }
}
