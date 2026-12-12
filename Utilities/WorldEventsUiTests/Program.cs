using System.Reflection;
using System.Runtime.CompilerServices;
using Intersect;
using Intersect.Client.Framework.Gwen;
using Intersect.Client.Framework.Gwen.Control;
using Intersect.Client.Interface.Game;
using Intersect.Client.Localization;
using Intersect.Network.Packets.WorldEvents;
using MessagePack;
using Base = Intersect.Client.Framework.Gwen.Control.Base;
using Button = Intersect.Client.Framework.Gwen.Control.Button;
using Label = Intersect.Client.Framework.Gwen.Control.Label;
using Point = Intersect.Point;

internal static class Program
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static IEnumerable<Base> All(Base root) { foreach (var c in root.Children) { yield return c; foreach (var child in All(c)) yield return child; } }
    private static void Set(object value, string name, object next) => value.GetType().GetField(name, Hidden)!.SetValue(value, next);
    private static void Click(Button button)
    {
        Intersect.Client.Framework.Gwen.Input.InputHandler.HoveredControl = button;
        var input = typeof(Base).GetMethod("InputMouseButtonState", Hidden)!;
        input.Invoke(button, [Intersect.Client.Framework.Input.MouseButton.Left, new Point(1, 1), true, false]);
        input.Invoke(button, [Intersect.Client.Framework.Input.MouseButton.Left, new Point(1, 1), false, false]);
    }
    [STAThread] private static void Main()
    {
        typeof(Options).GetProperty(nameof(Options.Instance))!.SetValue(null, new Options());
        Intersect.Core.ApplicationContext.Context.Value = DispatchProxy.Create<Intersect.Core.IApplicationContext, LogProxy>();
        _ = new TestContentManager();
        var output = Path.Combine("validation-local", "world-events-ui"); Directory.CreateDirectory(output);
        foreach (var lang in new[] { "en", "fr", "es" })
        foreach (var size in new[] { new Point(640, 480), new Point(1280, 720), new Point(1920, 1080) })
        {
            typeof(ClientLanguages).GetProperty(nameof(ClientLanguages.Current))!.SetValue(null, lang);
            using var renderer = new DrawingRenderer(size.X, size.Y);
            using var skin = new EquipmentSkin(renderer);
            using var canvas = new Canvas(skin) { Size = size };
            var ui = (GameInterface)RuntimeHelpers.GetUninitializedObject(typeof(GameInterface));
            Set(ui, "<GameCanvas>k__BackingField", canvas);
            var statuses = new Dictionary<Guid, WorldBossStatusPacket>();
            Set(ui, "_worldBossStatuses", statuses); Set(ui, "_finishedWorldBossNpcs", new Dictionary<Guid, long>());
            Set(ui, "_invasionStatuses", new Dictionary<Guid, InvasionStatusPacket>());
            void Render() { canvas.RenderCanvas(TimeSpan.FromMilliseconds(16), TimeSpan.Zero); canvas.RenderCanvas(TimeSpan.FromMilliseconds(16), TimeSpan.Zero); }
            var bossId = Guid.NewGuid(); var oldNpc = Guid.NewGuid(); var newNpc = Guid.NewGuid();
            WorldBossStatusPacket Status(Guid npc) => new() { Active = true, BossId = bossId, NpcId = npc,
                Name = "Rat King", Health = 800, MaxHealth = 1000, ExpiresAtUnixMilliseconds = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds() };
            ui.UpdateWorldBossStatus(Status(oldNpc)); ui.OnWorldBossNpcDied(oldNpc);
            ui.UpdateWorldBossStatus(Status(newNpc));
            ui.UpdateWorldBossStatus(new() { BossId = bossId, NpcId = oldNpc });
            Check(statuses.TryGetValue(bossId, out var active) && active.NpcId == newNpc, "An old terminal status hides the new boss");
            var result = new WorldBossResultPacket { BossId = bossId, NpcId = oldNpc, Name = "Rat King", Victory = true,
                Rank = 1, ParticipantCount = 20, ContributionDamage = 5000, ContributionPercent = 50,
                RewardQualified = true, RewardPercentOfBase = 150, ExperienceAwarded = 22500,
                TopDamagers = Enumerable.Range(1, 5).Select(i => new WorldBossRankEntry { PlayerName = "Compagnon au nom très long " + i, Damage = 5000 / i }).ToArray() };
            result = MessagePackSerializer.Deserialize<WorldBossResultPacket>(MessagePackSerializer.Serialize(result));
            Check(result.NpcId == oldNpc && result.ExperienceAwarded == 22500, "Boss result identity and legacy fields must round trip");
            ui.ShowWorldBossResult(result);
            Check(statuses.TryGetValue(bossId, out active) && active.NpcId == newNpc, "An old result closes the newly spawned boss");
            ui.UpdateWorldBossStatus(Status(oldNpc));
            Check(statuses[bossId].NpcId == newNpc, "Delayed defeated boss must not replace a new spawn");
            ui.OnWorldBossNpcDied(newNpc); Check(statuses.Count == 0, "Actual new boss death closes its HUD");
            var invasionA = Guid.NewGuid(); var invasionB = Guid.NewGuid();
            InvasionStatusPacket Invasion(Guid id, long start) => new() { InvasionId = id, Active = true,
                Name = "Polonya Invasion", StartedAtUnixMilliseconds = start, Wave = 1, WaveCount = 3,
                ObjectiveHealth = 800, ObjectiveMaxHealth = 1000 };
            ui.UpdateInvasionStatus(Invasion(invasionA, 1));
            ui.UpdateInvasionStatus(Invasion(invasionB, 2));
            var invasionHud = (Base)typeof(GameInterface).GetField("_invasionStatusWindow", Hidden)!.GetValue(ui)!;
            InvasionStatusPacket SelectedInvasion() => (InvasionStatusPacket)invasionHud.GetType().GetField("_state", Hidden)!.GetValue(invasionHud)!;
            Check(SelectedInvasion().InvasionId == invasionA, "Concurrent status updates must keep a stable HUD");
            Check(!ui.TryShowInvasionAnnouncement("INVASION IN 5 MINUTES", 5000), "Reminder must not replace the active defense HUD");
            ui.UpdateInvasionStatus(new() { InvasionId = invasionA });
            Check(!invasionHud.IsHidden && SelectedInvasion().InvasionId == invasionB, "Ending one invasion hides the other");
            ui.UpdateInvasionStatus(new() { InvasionId = Guid.NewGuid() });
            Check(!invasionHud.IsHidden, "An unrelated end packet hides the active invasion");
            ui.UpdateInvasionStatus(new() { InvasionId = invasionB });
            Check(invasionHud.IsHidden, "Final invasion end must hide the HUD");
            var bossWindow = (Base)typeof(GameInterface).GetField("_worldBossResultWindow", Hidden)!.GetValue(ui)!;
            var invasionType = typeof(GameInterface).Assembly.GetType("Intersect.Client.Interface.Game.InvasionResultWindow", true)!;
            var invasionWindow = (Base)Activator.CreateInstance(invasionType, [canvas])!;
            void ValidateResult(Base window, string name, bool victory)
            {
                Render(); Check(!window.IsHidden && window.Width <= size.X && window.Height <= size.Y, "Result exceeds viewport");
                var button = All(window).OfType<Button>().Single(x => x.Name == "ResultContinue");
                Check(!button.IsDisabled && button.TextWidth < button.Width, "Continue is inaccessible");
                Check(button.Text == ClientLanguages.Text("Continue"), "Continue localization missing");
                foreach (var label in All(window).OfType<Label>().Where(x => x.Name is "ResultHeadline" or "ResultExperience"))
                    Check(label.TextWidth <= label.Width + 1, "Result headline or EXP clipped: " + label.Name);
                Check(window.InterfaceWindowSounds?.Open == (victory ? UiCue.Reward : UiCue.Notice), "Outcome audio cue mismatch");
                renderer.Clear(); Render(); renderer.Bitmap.Save(Path.Combine(output, $"{name}-{(victory ? "victory" : "defeat")}-{lang}-{size.X}x{size.Y}.png"));
                Click(button); Check(window.IsHidden, "Continue must close the result without server input");
            }
            bossWindow.Hide();
            foreach (var victory in new[] { true, false })
            {
                result.Victory = victory; result.RewardQualified = victory; result.ExperienceAwarded = victory ? 22500 : 0;
                ui.ShowWorldBossResult(result); ValidateResult(bossWindow, "boss", victory);
                invasionType.GetMethod("Apply")!.Invoke(invasionWindow, [new InvasionResultPacket {
                    InvasionId = Guid.NewGuid(), Name = "Polonya Invasion", Victory = victory,
                    WaveCount = 3, WavesCompleted = victory ? 3 : 2, ObjectiveHealthRemaining = victory ? 2400 : 0,
                    ParticipantCount = 20, ContributionDamage = 3500, ContributionHealing = 1500,
                    ContributionPercent = 25, RewardPercentOfBase = victory ? 125 : 0, ExperienceAwarded = victory ? 20000 : 0 }]);
                ValidateResult(invasionWindow, "invasion", victory);
            }
            System.Console.WriteLine($"PASS {lang} {size.X}x{size.Y}: respawn identities, result controls, translations, outcome audio and four renders");
        }
    }
}
public class LogProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == "get_Logger"
        ? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance
        : method?.ReturnType.IsValueType == true ? Activator.CreateInstance(method.ReturnType) : null;
}
