using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Intersect.Enums;
using Intersect.Framework.Core.GuildHeadquarters;
using Intersect.Framework.Core.GameObjects.Maps;
using Intersect.Server.Database.PlayerData.Players;
using Intersect.Server.Entities;
using Intersect.Server.GuildHeadquarters;
using Intersect.Server.Networking;
using NUnit.Framework;

namespace Intersect.Tests.Server;

public sealed partial class GuildHeadquartersTests
{
    private sealed class VisitWorld : IDisposable
    {
        private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
        internal readonly HeadquartersWorld Maps = new();
        internal readonly Guild Guild = new();
        internal readonly List<Player> Players = [];
        internal readonly IDictionary Online = (IDictionary)typeof(Player).GetField("OnlinePlayersById", Static)!.GetValue(null)!;
        internal readonly IDictionary Visits = (IDictionary)typeof(HeadquartersRuntime).GetField("Visits", Static)!.GetValue(null)!;
        internal readonly HeadquartersInvitations Invitations = (HeadquartersInvitations)typeof(HeadquartersRuntime).GetField("Invitations", Static)!.GetValue(null)!;
        internal VisitWorld()
        {
            typeof(Guild).GetProperty(nameof(Guild.GuildInstanceId))!.SetValue(Guild, Guid.NewGuid());
            Intersect.Server.Database.PlayerData.Players.Guild.Guilds[Guild.Id] = Guild;
        }
        internal Player Player(bool member = false, Guid id = default)
        {
            var player = new Player { Id = id == Guid.Empty ? Guid.NewGuid() : id, InGame = true,
                MapId = Maps.Outside.Id, Client = (Client)RuntimeHelpers.GetUninitializedObject(typeof(Client)) };
            GC.SuppressFinalize(player); Players.Add(player); Online[player.Id] = player;
            if (member)
            {
                player.Guild = Guild; player.GuildRank = 0;
                Guild.Members[player.Id] = new(player.Id, "Member", 0, 1, "Human", "Hall");
            }
            return player;
        }
        internal void Admit(Player player, Guid host = default, long? until = null)
        {
            var location = new HeadquartersVisit { GuildId = Guild.Id, InstanceId = Guild.GuildInstanceId,
                MapId = Maps.Hall.Id, ReturnMapId = Maps.Outside.Id, ReturnX = 7, ReturnY = 8 };
            player.HeadquartersVisit = location;
            player.MapId = Maps.Hall.Id; player.MapInstanceId = location.InstanceId; player.InstanceType = MapInstanceType.Shared;
            var type = typeof(HeadquartersRuntime).GetNestedType("Admission", BindingFlags.NonPublic)!;
            Visits[player.Id] = Activator.CreateInstance(type, player, Guild, location, host, until ?? Environment.TickCount64 + 60000)!;
        }
        public void Dispose()
        {
            foreach (var player in Players)
            {
                Online.Remove(player.Id); Visits.Remove(player.Id); Invitations.RemovePlayer(player.Id);
                player.Client = null; player.Guild = null;
            }
            Intersect.Server.Database.PlayerData.Players.Guild.Guilds.TryRemove(Guild.Id, out _); Maps.Dispose();
        }
    }

    [Test]
    public void HeadquartersOpenAndInviteDoNotSwallowAQuickInvitationResponse()
    {
        using var world = new VisitWorld(); var player = world.Player();
        var token = world.Invitations.Create(Guid.NewGuid(), player.Id, world.Guild.Id, Environment.TickCount64);
        HeadquartersRuntime.Handle(player, new() { Action = HeadquartersAction.Open });
        // A preceding invite attempt must not block a different action for three seconds either.
        HeadquartersRuntime.Handle(player, new() { Action = HeadquartersAction.Invite, Name = "Guest" });
        HeadquartersRuntime.Handle(player, new() { Action = HeadquartersAction.DeclineInvitation, InvitationId = token });
        Assert.That(world.Invitations.Take(token, player.Id, Environment.TickCount64), Is.Null, "The response was processed immediately.");
        var repeated = world.Invitations.Create(Guid.NewGuid(), player.Id, world.Guild.Id, Environment.TickCount64);
        player.HeadquartersNextRequests[HeadquartersAction.DeclineInvitation] = long.MaxValue;
        HeadquartersRuntime.Handle(player, new() { Action = HeadquartersAction.DeclineInvitation, InvitationId = repeated });
        Assert.That(world.Invitations.Take(repeated, player.Id, Environment.TickCount64), Is.Not.Null, "Repeated requests remain throttled.");
    }

    [TestCase("request")]
    [TestCase("update")]
    [TestCase("leave")]
    [TestCase("disconnect")]
    public void HeadquartersOldSessionCannotRemoveReplacementVisitOrInvitations(string callback)
    {
        using var world = new VisitWorld(); var old = world.Player(true); var current = world.Player(true, old.Id);
        world.Admit(current);
        var returnJson = current.GuildHeadquartersVisitJson;
        var guest = world.Player();
        var token = world.Invitations.Create(current.Id, guest.Id, world.Guild.Id, Environment.TickCount64);
        switch (callback)
        {
            case "request": HeadquartersRuntime.Handle(old, new() { Action = HeadquartersAction.Leave }); break;
            case "update": HeadquartersRuntime.Update(old); break;
            case "leave": HeadquartersRuntime.Leave(old); break;
            case "disconnect": HeadquartersRuntime.Disconnect(old); break;
        }
        Assert.That(HeadquartersRuntime.CanWarp(current, world.Maps.Hall.Id, world.Guild.GuildInstanceId), Is.True);
        Assert.That(current.GuildHeadquartersVisitJson, Is.EqualTo(returnJson));
        Assert.That(world.Invitations.Take(token, guest.Id, Environment.TickCount64), Is.Not.Null);
        HeadquartersRuntime.Disconnect(current);
        Assert.That(HeadquartersRuntime.CanWarp(current, world.Maps.Hall.Id, world.Guild.GuildInstanceId), Is.False);
    }

    [Test]
    public void HeadquartersOldAdmissionIsCleanedWithoutRevokingReplacementInvitations()
    {
        using var world = new VisitWorld(); var old = world.Player(true); world.Admit(old);
        var current = world.Player(true, old.Id); var guest = world.Player();
        var token = world.Invitations.Create(current.Id, guest.Id, world.Guild.Id, Environment.TickCount64);
        HeadquartersRuntime.Disconnect(old);
        Assert.That(world.Visits.Contains(current.Id), Is.False, "An old visit must not prevent re-entry.");
        Assert.That(world.Invitations.Take(token, guest.Id, Environment.TickCount64), Is.Not.Null);
        world.Admit(current);
        Assert.That(HeadquartersRuntime.CanWarp(current, world.Maps.Hall.Id, world.Guild.GuildInstanceId), Is.True);
    }

    [TestCase("offline")]
    [TestCase("rank")]
    [TestCase("membership")]
    [TestCase("expired")]
    [TestCase("disabled")]
    public void HeadquartersVisitorAdmissionIsBoundToGuildInstanceAndCurrentHostPermission(string reason)
    {
        using var world = new VisitWorld(); var host = world.Player(true); var guest = world.Player();
        world.Admit(guest, host.Id);
        Assert.That(HeadquartersRuntime.IsVisitor(guest), Is.True);
        Assert.That(HeadquartersRuntime.CanWarp(guest, world.Maps.Hall.Id, world.Guild.GuildInstanceId), Is.True);
        Assert.That(HeadquartersRuntime.CanWarp(guest, world.Maps.Hall.Id, Guid.NewGuid()), Is.False, "Other guild instances are private.");
        Assert.That(guest.OpenBank(true), Is.False, "A guest cannot open the native guild bank.");
        switch (reason)
        {
            case "offline": world.Online.Remove(host.Id); break;
            case "rank": host.GuildRank = 99; break;
            case "membership": world.Guild.Members.TryRemove(host.Id, out _); break;
            case "expired": world.Admit(guest, host.Id, Environment.TickCount64 - 1); break;
            case "disabled": world.Maps.Configuration.AllowVisitors = false; break;
        }
        Assert.That(HeadquartersRuntime.CanWarp(guest, world.Maps.Hall.Id, world.Guild.GuildInstanceId), Is.False);
    }
}
