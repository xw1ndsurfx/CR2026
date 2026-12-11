using System.Reflection;
using Intersect.Client.Framework.GenericClasses;
using Intersect.Client.Framework.Input;
using Intersect.Client.Interface.Game;
using Intersect.Client.Localization;
using Intersect.Framework.Core.Tutorials;
using NUnit.Framework;

namespace Intersect.Tests.Client;

[TestFixture, NonParallelizable]
public sealed class AdvancedCombatHudTests
{
    [TestCase("en")] [TestCase("fr")] [TestCase("es")]
    public void TrainingUsesTheConfiguredActionRatherThanDefaultKeys(string language)
    {
        var previous = ClientLanguages.Current;
        try
        {
            typeof(ClientLanguages).GetProperty(nameof(ClientLanguages.Current))!.SetValue(null,language);
            var expected = new Dictionary<TutorialObjective,Control> {
                [TutorialObjective.CombatDodge]=Control.Dodge, [TutorialObjective.CombatPerfectParry]=Control.Block,
                [TutorialObjective.CombatCounterattack]=Control.CounterAttack, [TutorialObjective.CombatFinisher]=Control.AttackInteract };
            foreach (var (objective,control) in expected)
            {
                Control? requested = null;
                var text = AdvancedCombatHud.TrainingText(objective,c => { requested=c; return "Ctrl+F8"; });
                Assert.That(requested,Is.EqualTo(control)); Assert.That(text,Does.Contain("Ctrl+F8"));
                Assert.That(text,Does.Not.Contain("{0}"));
            }
            Assert.That(AdvancedCombatHud.TrainingText(null,_=>"X"),Is.Empty);
        }
        finally { typeof(ClientLanguages).GetProperty(nameof(ClientLanguages.Current))!.SetValue(null,previous); }
    }

    [TestCase(800,600,1)] [TestCase(800,600,3)] [TestCase(1280,720,2)] [TestCase(1920,1080,1)]
    public void EnduranceStaysAboveActualSkillRowsAndInsideTheCanvas(int width,int height,int rows)
    {
        var bar=new Rectangle(width/2-200,height-100-rows*40,400,rows*40);
        var hud=AdvancedCombatHud.LayoutFor(width,height,bar);
        Assert.That(hud.Bottom,Is.LessThan(bar.Y));
        Assert.That(hud.X,Is.GreaterThanOrEqualTo(0)); Assert.That(hud.Y,Is.GreaterThanOrEqualTo(0));
        Assert.That(hud.Right,Is.LessThanOrEqualTo(width));
    }
}
