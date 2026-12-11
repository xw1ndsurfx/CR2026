using System.Reflection;
using Intersect;
using Intersect.Client.Framework.Gwen.Control;
using Intersect.Client.Interface.Game;
using Intersect.Client.Localization;
using Intersect.Framework.Core.Tutorials;
using Intersect.Network.Packets.Server;
using Base = Intersect.Client.Framework.Gwen.Control.Base;
using Rectangle = Intersect.Client.Framework.GenericClasses.Rectangle;
using Console = System.Console;
using Point = Intersect.Point;
using Label = Intersect.Client.Framework.Gwen.Control.Label;

// Production Gwen controls with explicit fixtures. GDI+ previews do not validate GPU rendering or a live session.
internal static class Program
{
    private const BindingFlags Hidden=BindingFlags.Instance|BindingFlags.NonPublic;
    [STAThread] private static void Main()
    {
        typeof(Options).GetProperty(nameof(Options.Instance))!.SetValue(null,new Options());
        Intersect.Core.ApplicationContext.Context.Value=DispatchProxy.Create<Intersect.Core.IApplicationContext,LogProxy>();
        Intersect.Client.General.Globals.ContentManager=new TestContentManager();
        var type=typeof(GameInterface).Assembly.GetType("Intersect.Client.Interface.Game.AdvancedCombatHud",true)!;
        Directory.CreateDirectory("validation-local/advanced-combat-ui");
        foreach(var language in new[]{"en","fr","es"})
        foreach(var size in new[]{new Point(800,600),new Point(1280,720),new Point(1920,1080)})
        {
            typeof(ClientLanguages).GetProperty(nameof(ClientLanguages.Current))!.SetValue(null,language);
            using var renderer=new DrawingRenderer(size.X,size.Y); using var skin=new DrawingSkin(renderer);
            using var canvas=new Canvas(skin){Size=size};
            var hud=(Base)Activator.CreateInstance(type,Hidden,null,[canvas],null)!;
            foreach(var phase in new[]{"parry","exhausted","boss","spell"})
            {
                type.GetMethod("Apply",Hidden)!.Invoke(hud,[new AdvancedCombatStatePacket(Guid.NewGuid(),true,
                    phase=="exhausted"?8:85,100,1800,phase=="exhausted"?AdvancedCombatFeedback.Exhausted:AdvancedCombatFeedback.PerfectParry)
                    {ComboEnabled=true,ComboHits=2,ComboRemainingMs=2500}]);
                type.GetMethod("SetTrainingHint",Hidden)!.Invoke(hud,[TutorialObjective.CombatCounterattack]);
                hud.Show(); type.GetMethod("Update",Hidden)!.Invoke(hud,[new Rectangle(size.X/2-200,size.Y-185,400,75)]);
                if(phase=="boss")type.GetMethod("NotifyBossCombo",Hidden)!.Invoke(hud,[2,3]);
                if(phase=="spell")type.GetMethod("NotifySpellTelegraph",Hidden)!.Invoke(hud,null);
                renderer.Clear(); for(var i=0;i<3;i++)canvas.RenderCanvas(TimeSpan.FromMilliseconds(16),TimeSpan.Zero);
                if(hud.X<0||hud.Y<0||hud.Right>size.X||hud.Bottom>size.Y-185)throw new Exception("HUD overlaps action bars or leaves screen");
                foreach(var label in hud.Children.OfType<Label>())
                    if(label.Right>hud.Width||label.Bottom>hud.Height)throw new Exception("Label outside HUD: "+label.Name);
                renderer.Bitmap.Save($"validation-local/advanced-combat-ui/{phase}-{language}-{size.X}x{size.Y}.png");
            }
            Console.WriteLine($"PASS advanced combat UI {language} {size.X}x{size.Y}: parry/exhausted/boss/spell");
        }
    }
}
public class LogProxy:DispatchProxy
{
    protected override object? Invoke(MethodInfo? method,object?[]? args)=>method?.Name=="get_Logger"?Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance:
        method?.ReturnType.IsValueType==true?Activator.CreateInstance(method.ReturnType):null;
}
