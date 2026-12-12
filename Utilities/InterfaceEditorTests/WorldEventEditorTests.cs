using System.Globalization;
using System.Reflection;
using Intersect.Editor.Forms.Editors;
using Intersect.Framework.Core.WorldEvents.WorldBosses;

internal static class WorldEventEditorTests
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    internal static void Run()
    {
        var previous = WorldBossConfiguration.Instance.ToJson();
        var culture = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var locale in new[] { "en", "fr", "es" })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(locale);
                InvasionEditorTests.Run(); InvasionConditionEditorTests.Run();
                var source = new WorldBossDefinition { Id = Guid.NewGuid(), NpcId = Guid.NewGuid(), MapId = Guid.NewGuid(),
                    Name = "Boss validation", SpawnX = 12, SpawnY = 18, StartHour = 0, StartMinute = 5,
                    AnnouncementSound = "interface/notice_v1.wav", RewardExperience = 12500,
                    MinimumContributionPercent = 5, MinimumRewardPercent = 25, MaximumRewardPercent = 200,
                    ReminderMessage = "{name}: {map} ({x}, {y}) - {remaining}" };
                WorldBossConfiguration.Load(new WorldBossConfiguration { Bosses = [source] }.ToJson());
                using var form = new FrmWorldBossConfiguration(); form.CreateControl(); form.PerformLayout();
                object Field(string name) => typeof(FrmWorldBossConfiguration).GetField(name, Hidden)!.GetValue(form)!;
                Guid Selection(string name) { var item = ((ComboBox)Field(name)).SelectedItem!; return (Guid)item.GetType().GetProperty("Id")!.GetValue(item)!; }
                Check(Selection("_npc") == source.NpcId && Selection("_map") == source.MapId, "Unloaded selections lost their saved IDs");
                ((NumericUpDown)Field("_minimumContribution")).Value = 12;
                ((NumericUpDown)Field("_rewardExp")).Value = 30000;
                ((NumericUpDown)Field("_lifetime")).Value = 2;
                ((ComboBox)Field("_sound")).Text = "interface/reward_v1.wav";
                typeof(FrmWorldBossConfiguration).GetMethod("PersistCurrent", Hidden)!.Invoke(form, null);
                var stored = ((List<WorldBossDefinition>)Field("_bosses"))[0];
                var copy = WorldBossConfiguration.FromJson(new WorldBossConfiguration { Bosses = [stored] }.ToJson()).Bosses[0];
                Check(copy.Id == source.Id && copy.MapId == source.MapId && copy.NpcId == source.NpcId, "Saving replaces the selected encounter");
                Check(copy.MinimumContributionPercent == 12 && copy.RewardExperience == 30000 && copy.LifetimeMinutes == 2, "Reward/lifetime settings not persisted");
                Check(copy.AnnouncementSound == "interface/reward_v1.wav" && copy.ReminderMessage == source.ReminderMessage, "Media selection or authored placeholders changed");
                Check(source.MinimumContributionPercent == 5 && source.RewardExperience == 12500, "Editor changed the source draft");
                System.Console.WriteLine($"PASS world events editor {locale}: invasion targets/events, boss identity, schedules, rewards and sound selection");
            }
        }
        finally { WorldBossConfiguration.Load(previous); CultureInfo.CurrentUICulture = culture; }
    }
}
