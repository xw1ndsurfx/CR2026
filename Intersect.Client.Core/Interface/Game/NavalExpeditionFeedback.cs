using Intersect.Framework.Core.Naval;

namespace Intersect.Client.Interface.Game;

/// <summary>One cue per observed transition; periodic snapshots and reopening stay quiet.</summary>
internal sealed class NavalExpeditionFeedback
{
    private Guid _run;
    private NavalExpeditionStatus _status;
    private int _stage, _ready;
    private string _message = "";

    internal string? Apply(NavalExpeditionView view)
    {
        var sameRun = view.RunId != Guid.Empty && view.RunId == _run;
        var ready = view.Members.Count(m => m.Ready);
        string? cue = null;
        if (view.Message == "Expedition reward received." && _message != view.Message) cue = "reward";
        else if (view.RunId != Guid.Empty)
        {
            if (!sameRun || view.Status != _status)
                cue = view.Status switch
                {
                    NavalExpeditionStatus.Preparing => "prepare",
                    NavalExpeditionStatus.Active when sameRun => "depart",
                    NavalExpeditionStatus.Completed => "complete",
                    NavalExpeditionStatus.Failed => "failed",
                    _ => null,
                };
            else if (view.Status == NavalExpeditionStatus.Active && view.StageIndex > _stage) cue = "stage";
            else if (view.Status == NavalExpeditionStatus.Preparing && ready > _ready) cue = "ready";
        }
        _run = view.RunId; _status = view.Status; _stage = view.StageIndex; _ready = ready; _message = view.Message;
        return cue == null ? null : $"naval_expeditions/{cue}_v1.wav";
    }
}
