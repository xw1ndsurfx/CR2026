using Intersect.Client.Framework.File_Management;
using Intersect.Client.Framework.GenericClasses;
using Intersect.Client.Framework.Gwen;
using Intersect.Client.Framework.Gwen.Control;
using Intersect.Client.Localization;
using Intersect.Client.Core.Controls;
using Intersect.Client.Framework.Input;
using Intersect.Framework.Core;
using Intersect.Framework.Core.Tutorials;
using Intersect.Network.Packets.Server;
using Intersect.Utilities;
using SkinBase = Intersect.Client.Framework.Gwen.Skin.Base;

namespace Intersect.Client.Interface.Game;

/// <summary>
/// Compact bronze/gold endurance HUD above the action bars. It never assumes a client-predicted
/// stamina value: every update is the authoritative value sent by the server.
/// </summary>
internal sealed class AdvancedCombatHud : Base
{
    private readonly Label _title;
    private readonly Label _amount;
    private readonly Label _controls;
    private readonly Label _feedback;
    private readonly Label _training;
    private TutorialObjective? _trainingObjective;
    private readonly Label _comboLabel;
    private bool _comboEnabled;
    private int _comboHits;
    private long _comboDeadline;

    private int _current = 100;
    private int _maximum = 100;
    private long _dodgeReadyAt;
    private long _feedbackUntil;
    private AdvancedCombatFeedback _recentFeedback;

    internal AdvancedCombatHud(Canvas parent) : base(parent, nameof(AdvancedCombatHud))
    {
        SetSize(276, 137);
        MouseInputEnabled = false;
        KeyboardInputEnabled = false;
        ShouldDrawBackground = false;

        var titleFont = GameContentManager.Current.GetFont("sourcesansproblack") ?? Skin.DefaultFont;
        var regular = GameContentManager.Current.GetFont("sourcesanspro") ?? Skin.DefaultFont;
        _title = new Label(this, "AdvancedCombatEnduranceLabel")
        {
            AutoSizeToContents = false, Font = titleFont, FontSize = 12,
            TextColorOverride = new Color(a: 255, r: 236, g: 201, b: 130),
            TextAlign = Pos.Left,
        };
        _title.SetBounds(13, 5, 140, 22);
        _title.Text = ClientLanguages.Text("Endurance");

        _amount = new Label(this, "AdvancedCombatEnduranceAmount")
        {
            AutoSizeToContents = false, Font = regular, FontSize = 10,
            TextColorOverride = Color.White, TextAlign = Pos.Right,
        };
        _amount.SetBounds(156, 6, 107, 21);

        _controls = new Label(this, "AdvancedCombatControlHints")
        {
            AutoSizeToContents = false, Font = regular, FontSize = 9,
            TextColorOverride = new Color(a: 255, r: 212, g: 200, b: 167),
            TextAlign = Pos.Left,
        };
        _controls.SetBounds(13, 55, 250, 15);

        _feedback = new Label(this, "AdvancedCombatFeedback")
        {
            AutoSizeToContents = false, Font = titleFont, FontSize = 10,
            TextColorOverride = new Color(a: 255, r: 246, g: 209, b: 123),
            TextAlign = Pos.Center,
        };
        _feedback.SetBounds(12, 70, 252, 17);
        _comboLabel = new Label(this, "AdvancedCombatPlayerComboProgress")
        {
            AutoSizeToContents = false, Font = regular, FontSize = 10,
            TextColorOverride = new Color(a: 255, r: 221, g: 182, b: 98),
            TextAlign = Pos.Center,
        };
        _comboLabel.SetBounds(12, 88, 252, 20);
        _training = new Label(this, "AdvancedCombatTrainingHint")
        {
            AutoSizeToContents = false, Font = regular, FontSize = 10,
            TextColorOverride = new Color(a: 255, r: 135, g: 193, b: 212),
            TextAlign = Pos.Center,
        };
        _training.SetBounds(12, 110, 252, 20);
        Hide();
    }

    internal void SetTrainingHint(TutorialObjective? objective)
    {
        _trainingObjective = objective;
        _training.Text = TrainingText(objective, KeyCaption);
        EventPanelText.Fit(_training, _training.Text, 10, 8);
    }

    internal static string TrainingText(TutorialObjective? objective, Func<Control, string> keyCaption) =>
        objective switch
        {
            TutorialObjective.CombatDodge => ClientLanguages.Format("Training: dodge ({0})", keyCaption(Control.Dodge)),
            TutorialObjective.CombatPerfectParry => ClientLanguages.Format("Training: parry ({0})", keyCaption(Control.Block)),
            TutorialObjective.CombatCounterattack => ClientLanguages.Format("Training: counter ({0})", keyCaption(Control.CounterAttack)),
            TutorialObjective.CombatFinisher => ClientLanguages.Format("Training: combo ({0})", keyCaption(Control.AttackInteract)),
            _ => string.Empty,
        };

    private static string KeyCaption(Control control)
    {
        try
        {
            if (Controls.ActiveControls.TryGetMappingFor(control, out var mapping))
                return Hotbar.HotBarWindow.NavalKeyCaption(mapping.Bindings.FirstOrDefault(binding => binding.Key != Keys.None));
        }
        catch (InvalidOperationException) { /* Input can be unavailable while constructing the HUD. */ }
        return "-";
    }

    internal void NotifyBossEnrage()
    {
        _recentFeedback = AdvancedCombatFeedback.Exhausted;
        _feedback.Text = ClientLanguages.Text("BOSS ENRAGED!");
        _feedbackUntil = Timing.Global.Milliseconds + 2_000;
    }

    internal void NotifyBossCombo(int step, int total)
    {
        if (step < 1 || total is < 2 or > 3 || step > total)
            return;

        _recentFeedback = AdvancedCombatFeedback.Exhausted;
        _feedback.Text = ClientLanguages.Format("Boss combo {0}/{1} - MOVE!", step, total);
        _feedbackUntil = Timing.Global.Milliseconds + 1400;
    }

    internal void NotifySpellTelegraph()
    {
        _recentFeedback = AdvancedCombatFeedback.Dodge;
        _feedback.Text = ClientLanguages.Text("INCOMING SPELL - MOVE!");
        _feedbackUntil = Timing.Global.Milliseconds + 1_500;
    }

    internal void Apply(AdvancedCombatStatePacket packet)
    {
        _maximum = Math.Max(1, packet.Maximum);
        _current = Math.Clamp(packet.Current, 0, _maximum);
        _dodgeReadyAt = Timing.Global.Milliseconds + Math.Clamp(packet.DodgeCooldownMs, 0, 20_000);
        _comboEnabled = packet.ComboEnabled;
        _comboHits = Math.Clamp(packet.ComboHits, 0, 2);
        _comboDeadline = Timing.Global.Milliseconds + Math.Clamp(packet.ComboRemainingMs, 0, 6000);
        _amount.Text = $"{_current}/{_maximum}";
        if (packet.Feedback != AdvancedCombatFeedback.None)
        {
            _recentFeedback = packet.Feedback;
            _feedbackUntil = Timing.Global.Milliseconds + 1_100;
            _feedback.Text = packet.Feedback switch
            {
                AdvancedCombatFeedback.Dodge => ClientLanguages.Text("DODGE!"),
                AdvancedCombatFeedback.PerfectParry => ClientLanguages.Text("PERFECT PARRY!"),
                AdvancedCombatFeedback.CounterAttack => ClientLanguages.Text("COUNTERATTACK!"),
                AdvancedCombatFeedback.Exhausted => ClientLanguages.Text("NOT ENOUGH ENDURANCE"),
                AdvancedCombatFeedback.ComboHit => ClientLanguages.Text("COMBO!"),
                AdvancedCombatFeedback.ComboFinisher => ClientLanguages.Text("FINISHER 3/3!"),
                _ => string.Empty,
            };
        }
    }

    internal static Rectangle LayoutFor(int width, int height, Rectangle? actionBar = null)
    {
        var top = actionBar?.Y ?? height - 107;
        var center = actionBar is { } bar ? bar.X + bar.Width / 2 : width / 2;
        return new Rectangle(Math.Clamp(center - 138, 0, Math.Max(0, width - 276)),
            Math.Clamp(top - 145, 0, Math.Max(0, height - 137)), 276, 137);
    }

    internal void Update(Rectangle? actionBar = null)
    {
        if (IsHidden)
            return;

        var w = Parent?.Width ?? Width;
        var h = Parent?.Height ?? Height;
        var layout = LayoutFor(w, h, actionBar);
        SetPosition(layout.X, layout.Y);
        SetTrainingHint(_trainingObjective);
        var cooldown = Math.Max(0L, _dodgeReadyAt - Timing.Global.Milliseconds);
        _controls.Text = cooldown > 0
            ? ClientLanguages.Format("Dodge in {0:0.0}s", cooldown / 1000d)
            : ClientLanguages.Text("Dodge ready");
        if (Timing.Global.Milliseconds >= _feedbackUntil)
            _feedback.Text = string.Empty;

        var comboRemaining = Math.Max(0L, _comboDeadline - Timing.Global.Milliseconds);
        _comboLabel.Text = _comboEnabled && _comboHits > 0 && comboRemaining > 0
            ? ClientLanguages.Format("Combo {0}/3 - {1:0.0}s",
                _comboHits, comboRemaining / 1000d)
            : string.Empty;
    }

    protected override void Render(SkinBase skin)
    {
        if (IsHidden)
            return;

        var renderer = skin.Renderer;
        var now = Timing.Global.Milliseconds;
        Fill(renderer, new Color(a: 234, r: 26, g: 23, b: 23), 0, 0, Width, Height);
        Fill(renderer, new Color(a: 255, r: 125, g: 89, b: 46), 0, 0, Width, 2);
        Fill(renderer, new Color(a: 255, r: 125, g: 89, b: 46), 0, Height - 2, Width, 2);
        Fill(renderer, new Color(a: 255, r: 125, g: 89, b: 46), 0, 0, 2, Height);
        Fill(renderer, new Color(a: 255, r: 125, g: 89, b: 46), Width - 2, 0, 2, Height);

        Fill(renderer, new Color(a: 255, r: 55, g: 47, b: 38), 12, 32, Width - 24, 15);
        var fraction = _current / (double)Math.Max(1, _maximum);
        var filled = (int)Math.Round((Width - 28) * fraction);
        var color = fraction <= 0.22
            ? new Color(a: 255, r: 193, g: 72, b: 43)
            : new Color(a: 255, r: 212, g: 169, b: 77);
        Fill(renderer, color, 14, 34, filled, 11);

        if (now < _feedbackUntil)
        {
            var flash = _recentFeedback switch
            {
                AdvancedCombatFeedback.Dodge => new Color(a: 180, r: 65, g: 146, b: 191),
                AdvancedCombatFeedback.PerfectParry => new Color(a: 180, r: 245, g: 202, b: 99),
                AdvancedCombatFeedback.CounterAttack => new Color(a: 180, r: 212, g: 151, b: 54),
                _ => new Color(a: 150, r: 202, g: 72, b: 47),
            };
            Fill(renderer, flash, 9, 50, Width - 18, 2);
        }
        base.Render(skin);
    }

    private static void Fill(
        Intersect.Client.Framework.Gwen.Renderer.Base renderer,
        Color color, int x, int y, int width, int height)
    {
        if (width < 1 || height < 1)
            return;
        renderer.DrawColor = color;
        renderer.DrawFilledRect(new Rectangle(x, y, width, height));
    }
}
