using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Intersect.Enums;
using Intersect.Framework.Core;
using Intersect.Framework.Core.Dungeons;
using Intersect.Framework.Core.GameObjects.Maps;
using Intersect.Framework.Core.GameObjects.NPCs;
using Intersect.Framework.Core.Matchmaking;
using Intersect.Framework.Core.Naval;
using Intersect.Network.Packets.PartyLobbies;
using Intersect.Server.Core.MapInstancing;
using Intersect.Server.Database;
using Intersect.Server.Dungeons;
using Intersect.Server.Entities;
using Intersect.Server.Maps;
using Intersect.Server.Matchmaking;
using Intersect.Server.PartyLobbies;
using NUnit.Framework;

namespace Intersect.Tests.Server.Matchmaking;

[TestFixture, NonParallelizable]
public sealed class GroupDungeonRuntimeTests
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private static FieldInfo Field(Type type, string name) => type.GetField(name, Static)!;
    private sealed class Participant : Player
    {
        internal bool RefuseEntry;
        public override void Warp(Guid map, float x, float y, Direction direction, bool adminWarp = false,
            int zOverride = 0, bool mapSave = false, bool fromWarpEvent = false,
            MapInstanceType? mapInstanceType = null, bool fromLogin = false, bool forceInstanceChange = false)
        {
            if (RefuseEntry && mapInstanceType == MapInstanceType.Shared) return;
            base.Warp(map, x, y, direction, adminWarp, zOverride, mapSave, fromWarpEvent,
                mapInstanceType, fromLogin, forceInstanceChange);
        }
    }

    private sealed class World : IDisposable
    {
        private readonly Options _options = Options.Instance;
        private readonly object? _lobby = Field(typeof(LobbyConfigurationRuntime), "_current").GetValue(null);
        private readonly object? _dungeons = Field(typeof(DungeonConfigurationRuntime), "_current").GetValue(null);
        private readonly object? _grids = Field(typeof(DbInterface), "mapGrids").GetValue(null);
        internal readonly MatchmakingQueue Queue = (MatchmakingQueue)Field(typeof(MatchmakingRuntime), "Queue").GetValue(null)!;
        internal readonly ConcurrentDictionary<Guid, Player> Online = (ConcurrentDictionary<Guid, Player>)Field(typeof(Player), "OnlinePlayersById").GetValue(null)!;
        internal readonly MapController Origin, Destination;
        internal readonly Participant[] Players;
        internal readonly DungeonDefinition Dungeon;
        internal readonly MatchmakingEntry Entry;
        internal long Now = Timing.Global.Milliseconds + 1000;

        internal World(int count = 2)
        {
            typeof(Options).GetProperty(nameof(Options.Instance))!.SetValue(null, new Options());
            Options.Instance.Instancing.RejoinableSharedInstances = true;
            Origin = Map(); Destination = Map();
            Field(typeof(DbInterface), "mapGrids").SetValue(null, new List<MapGrid> { new(Origin.Id, 0), new(Destination.Id, 1) });
            Dungeon = new() { Name = "Group validation", MinimumPartySize = count, MaximumPartySize = count,
                MapIds = [Destination.Id], ExitMapId = Origin.Id, ExitX = 4, ExitY = 5,
                CompletionRequirements = DungeonCompletionRequirement.DefeatAllMonsters };
            Entry = new() { Enabled = true, Activity = MatchmakingActivity.Dungeon, ContentId = Dungeon.Id,
                EntryMapId = Destination.Id, EntryX = 2, EntryY = 3, TargetPlayers = count };
            Field(typeof(DungeonConfigurationRuntime), "_current").SetValue(null, new DungeonConfiguration { Dungeons = [Dungeon] });
            Field(typeof(LobbyConfigurationRuntime), "_current").SetValue(null, new LobbyConfiguration { Matchmaking = new() { Entries = [Entry] } });
            Queue.Clear(); ResetRequests();
            Players = Enumerable.Range(0, count).Select(i => Create(Guid.NewGuid(), i)).ToArray();
        }
        private static MapController Map()
        {
            var map = new MapController(Guid.NewGuid()) { SurroundingMaps = [], SurroundingMapIds = [] };
            MapController.Lookup.Set(map.Id, map);
            var instance = new MapInstance(map, Guid.Empty, null!);
            ((ConcurrentDictionary<Guid, MapInstance>)typeof(MapController).GetField("mInstances", Hidden)!.GetValue(map)!).TryAdd(Guid.Empty, instance);
            return map;
        }
        internal Participant Create(Guid id, int index = 0, bool placeInOrigin = true)
        {
            var p = new Participant { Id = id, Name = "Member " + index, InGame = true, Level = 10,
                MapId = Origin.Id, X = 4 + index, Y = 5, Equipment = Enumerable.Repeat(-1, Options.Instance.Equipment.Slots.Count).ToArray() };
            GC.SuppressFinalize(p); p.SetMaxVital(Vital.Health, 100); p.SetVital(Vital.Health, 100);
            if (placeInOrigin) { Origin.TryGetInstance(Guid.Empty, out var instance); instance.AddEntity(p); }
            Online[p.Id] = p;
            return p;
        }
        internal void Request(Player p, MatchmakingAction action, Guid confirmation = default) =>
            MatchmakingRuntime.RequestAction(p, new() { Action = action, EntryId = Entry.Id, ConfirmationId = confirmation });
        internal void Tick(int elapsed = 1100) => MatchmakingRuntime.Update(Now += elapsed);
        internal MatchProposal Propose()
        {
            foreach (var p in Players) { Request(p, MatchmakingAction.Enqueue); Tick(); }
            return Queue.Proposals.Values.Single();
        }
        internal void ReadyAll(MatchProposal proposal)
        {
            foreach (var p in Players) { Request(p, MatchmakingAction.Ready, proposal.Id); Tick(); }
        }
        private static void ResetRequests()
        {
            foreach (var name in new[] { "Pending", "LastRequest" })
            {
                var value = Field(typeof(MatchmakingRuntime), name).GetValue(null)!;
                value.GetType().GetMethod("Clear")!.Invoke(value, null);
            }
            Field(typeof(MatchmakingRuntime), "_nextTick").SetValue(null, 0L);
        }
        public void Dispose()
        {
            Queue.Clear(); ResetRequests();
            var runs = (IDictionary)Field(typeof(DungeonRunRuntime), "RunsByInstance").GetValue(null)!;
            foreach (var p in Players) { runs.Remove(p.MapInstanceId); Online.TryRemove(p.Id, out _); }
            var controllers = (IDictionary)Field(typeof(InstanceProcessor), "InstanceControllers").GetValue(null)!;
            foreach (var map in new[] { Origin, Destination })
            {
                var instances = (ConcurrentDictionary<Guid, MapInstance>)typeof(MapController).GetField("mInstances", Hidden)!.GetValue(map)!;
                foreach (var id in instances.Keys.Where(id => id != Guid.Empty)) { runs.Remove(id); controllers.Remove(id); }
                map.ClearAllInstances(); MapController.Lookup.Delete(map);
            }
            Field(typeof(LobbyConfigurationRuntime), "_current").SetValue(null, _lobby);
            Field(typeof(DungeonConfigurationRuntime), "_current").SetValue(null, _dungeons);
            Field(typeof(DbInterface), "mapGrids").SetValue(null, _grids);
            typeof(Options).GetProperty(nameof(Options.Instance))!.SetValue(null, _options);
        }
    }

    [Test]
    public void RefreshBeforeEnqueueCannotSwallowThePlayersClick()
    {
        using var w = new World(); var p = w.Players[0];
        w.Request(p, MatchmakingAction.Open); w.Request(p, MatchmakingAction.Enqueue); w.Tick();
        Assert.That(w.Queue.TicketFor(p.Id), Is.Not.Null);
    }

    [Test]
    public void RapidReadyIsRetainedUntilTheRequestCooldownEnds()
    {
        using var w = new World(); var proposal = w.Propose(); var p = w.Players[0];
        w.Request(p, MatchmakingAction.Poll); w.Tick(1);
        w.Request(p, MatchmakingAction.Ready, proposal.Id); w.Tick(1); w.Tick(250);
        Assert.That(proposal.Ready, Does.Contain(p.Id));
    }

    [TestCase(MatchmakingAction.Cancel)] [TestCase(MatchmakingAction.Decline)]
    public void LeavingSearchWinsOverQueuedRefreshOrConfirmation(MatchmakingAction action)
    {
        using var w = new World(); var proposal = w.Propose(); var p = w.Players[0];
        w.Request(p, MatchmakingAction.Poll); w.Request(p, action, proposal.Id);
        w.Request(p, MatchmakingAction.Ready, proposal.Id); w.Tick();
        Assert.That(w.Queue.TicketFor(p.Id), Is.Null);
        Assert.That(w.Queue.TicketFor(w.Players[1].Id), Is.Not.Null);
        Assert.That(w.Queue.Proposals, Is.Empty);
    }

    [TestCase(true)] [TestCase(false)]
    public void EveryoneMustConfirmBeforeNativeDungeonEntryAndAnAttemptIsCountedOnce(bool rejoinable)
    {
        using var w = new World(); Options.Instance.Instancing.RejoinableSharedInstances = rejoinable;
        var proposal = w.Propose();
        w.Request(w.Players[0], MatchmakingAction.Ready, proposal.Id); w.Tick();
        Assert.That(w.Players.All(p => p.MapId == w.Origin.Id), Is.True);
        w.Request(w.Players[1], MatchmakingAction.Ready, proposal.Id); w.Tick();
        Assert.That(w.Players.All(p => p.MapId == w.Destination.Id && DungeonRunRuntime.IsPlayerInActiveRun(p)), Is.True);
        Assert.That(w.Players.Select(p => p.MapInstanceId).Distinct().Count(), Is.EqualTo(1));
        Assert.That(w.Players.All(p => p.Party.Count == 2 && !p.MatchmakingDeparting), Is.True);
        Assert.That(w.Queue.Tickets, Is.Empty);
        w.Request(w.Players[1], MatchmakingAction.Ready, proposal.Id); w.Tick();
        foreach (var p in w.Players) Assert.That(DungeonStatisticsRuntime.BuildState(p).Single().Attempts, Is.EqualTo(1));
    }

    [Test]
    public void FailedEntryRestoresBothOriginalGroupsLocationsAndDoesNotCountAttempts()
    {
        using var w = new World(3); w.Players[2].RefuseEntry = true;
        w.Players[0].Party = w.Players[1].Party = [w.Players[0], w.Players[1]];
        var groups = w.Players.Select(p => p.Party.Select(m => m.Id).ToArray()).ToArray();
        var positions = w.Players.Select(p => (p.MapId, p.X, p.Y)).ToArray();
        w.ReadyAll(w.Propose());
        Assert.That(w.Players.Select(p => (p.MapId, p.X, p.Y)), Is.EqualTo(positions));
        Assert.That(w.Players.Select(p => p.Party.Select(m => m.Id).ToArray()), Is.EqualTo(groups));
        Assert.That(w.Players.All(p => p.MapInstanceId == Guid.Empty && !p.MatchmakingDeparting), Is.True);
        Assert.That(w.Players.All(p => DungeonStatisticsRuntime.BuildState(p).Length == 0), Is.True);
        Assert.That(w.Queue.Tickets, Is.Empty);
    }

    [TestCase("disconnect")] [TestCase("reconnect")] [TestCase("party")] [TestCase("configuration")] [TestCase("combat")]
    public void EligibilityChangesRevokeTheReadyCheck(string change)
    {
        using var w = new World(); var proposal = w.Propose();
        w.Request(w.Players[0], MatchmakingAction.Ready, proposal.Id); w.Tick();
        switch (change)
        {
            case "disconnect": w.Players[1].InGame = false; break;
            case "reconnect": w.Create(w.Players[1].Id); break;
            case "party": w.Players[1].Party = [.. w.Players]; break;
            case "configuration": w.Dungeon.MinimumLevel++; break;
            case "combat": w.Players[1].CombatTimer = long.MaxValue; break;
        }
        w.Tick();
        Assert.That(w.Queue.Proposals, Is.Empty);
        Assert.That(w.Players.All(p => p.MapId == w.Origin.Id && !DungeonRunRuntime.IsPlayerInActiveRun(p)), Is.True);
    }

    [Test]
    public void AbandoningOneMemberDoesNotEvictTheOthersOrRewardTheLeaver()
    {
        using var w = new World();
        var boss = new NPCDescriptor(Guid.NewGuid());
        w.Dungeon.CompletionRequirements = DungeonCompletionRequirement.DefeatFinalBoss;
        w.Dungeon.FinalBossNpcId = boss.Id; w.Dungeon.Chest.Enabled = false;
        w.Dungeon.CompletionExperience = 5;
        w.ReadyAll(w.Propose());
        var first = w.Players[0]; var second = w.Players[1]; var instance = second.MapInstanceId;
        var runs = (IDictionary)Field(typeof(DungeonRunRuntime), "RunsByInstance").GetValue(null)!;
        var run = runs[instance]!;
        var runId = (Guid)run.GetType().GetProperty("Id")!.GetValue(run)!;
        Assert.That(DungeonRunRuntime.TryAbandon(first, runId), Is.True);
        Assert.That(DungeonRunRuntime.TryAbandon(first, runId), Is.False, "Repeated abandonment must not count twice.");
        Assert.That(first.MapId, Is.EqualTo(w.Origin.Id));
        Assert.That(DungeonRunRuntime.IsPlayerInActiveRun(second), Is.True);
        var experience = second.Exp;
        var enemy = new Npc(boss) { MapId = w.Destination.Id, MapInstanceId = instance, X = 2, Y = 3 };
        GC.SuppressFinalize(enemy);
        DungeonRunRuntime.OnNpcDied(enemy, second);
        DungeonRunRuntime.OnNpcDied(enemy, second);
        Assert.That(second.Exp, Is.EqualTo(experience + 5));
        Assert.That(second.MapId, Is.EqualTo(w.Origin.Id));
        var abandoned = DungeonStatisticsRuntime.BuildState(first).Single();
        var completed = DungeonStatisticsRuntime.BuildState(second).Single();
        Assert.That(abandoned.Failures, Is.EqualTo(1)); Assert.That(abandoned.Completions, Is.Zero);
        Assert.That(completed.Completions, Is.EqualTo(1)); Assert.That(completed.Failures, Is.Zero);
        Assert.That(DungeonRunRuntime.IsPlayerInActiveRun(second), Is.False);
    }

    [Test]
    public void ReconnectingAfterMatchedEntryRestoresTheSameRunAndPartyWithoutAnotherAttempt()
    {
        using var w = new World(); w.ReadyAll(w.Propose());
        var disconnected = w.Players[0]; var instanceId = disconnected.MapInstanceId;
        Assert.That(DungeonRunRuntime.PrepareDisconnect(disconnected), Is.True);
        disconnected.LeavePartyForDungeonDisconnect();
        w.Destination.TryGetInstance(instanceId, out var instance); instance.RemoveEntity(disconnected);
        InstanceProcessor.TryGetInstanceController(instanceId, out var controller); controller.RemovePlayer(disconnected.Id);
        var returning = w.Create(disconnected.Id, placeInOrigin: false);
        returning.MapId = w.Destination.Id; returning.X = disconnected.X; returning.Y = disconnected.Y;
        returning.InstanceType = MapInstanceType.Shared; returning.Variables = disconnected.Variables;
        Assert.That(DungeonRunRuntime.RecoverLogin(returning), Is.True);
        Assert.That(returning.MapInstanceId, Is.EqualTo(instanceId));
        Assert.That(DungeonRunRuntime.IsPlayerInActiveRun(returning), Is.True);
        Assert.That(returning.Party, Is.EquivalentTo(new Player[] { returning, w.Players[1] }));
        Assert.That(w.Players[1].Party, Does.Not.Contain(disconnected));
        Assert.That(DungeonStatisticsRuntime.BuildState(returning).Single().Attempts, Is.EqualTo(1));
    }

    [Test]
    public void ReadinessTimeoutKeepsOnlyTheReadyCohortAndRejectsItsOldToken()
    {
        using var w = new World(); var proposal = w.Propose();
        w.Request(w.Players[0], MatchmakingAction.Ready, proposal.Id); w.Tick();
        w.Tick(181000);
        Assert.That(w.Queue.TicketFor(w.Players[0].Id), Is.Not.Null);
        Assert.That(w.Queue.TicketFor(w.Players[1].Id), Is.Null);
        Assert.That(w.Queue.Proposals, Is.Empty);
        w.Request(w.Players[1], MatchmakingAction.Ready, proposal.Id); w.Tick();
        Assert.That(w.Players.All(p => p.MapId == w.Origin.Id), Is.True);
    }

    [Test]
    public void LastMomentDeclinePreventsDepartureEvenImmediatelyAfterReady()
    {
        using var w = new World(); var proposal = w.Propose();
        foreach (var p in w.Players) w.Request(p, MatchmakingAction.Ready, proposal.Id);
        w.Tick(200); // Process consent before the once-per-second launch tick.
        Assert.That(proposal.Ready.Count, Is.EqualTo(2));
        w.Request(w.Players[0], MatchmakingAction.Decline, proposal.Id); w.Tick(1);
        w.Tick();
        Assert.That(w.Queue.TicketFor(w.Players[0].Id), Is.Null);
        Assert.That(w.Players.All(p => p.MapId == w.Origin.Id), Is.True);
    }
}
