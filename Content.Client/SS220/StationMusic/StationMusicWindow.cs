using Content.Shared.SS220.StationMusic;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;

namespace Content.Client.SS220.StationMusic;

public sealed class StationMusicWindow : DefaultWindow
{
    private readonly StationMusicSystem _system;
    private readonly NetEntity _jukebox;
    private readonly Button _choose, _upload;
    private readonly Label _status;

    public StationMusicWindow(StationMusicSystem system, NetEntity jukebox)
    {
        _system = system;
        _jukebox = jukebox;
        _system.OpenUpload(jukebox);
        Title = Loc.GetString("station-music-choose");
        var layout = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Vertical, SeparationOverride = 6 };
        Contents.AddChild(layout);
        var row = new BoxContainer { SeparationOverride = 4 };
        layout.AddChild(row);
        _choose = new Button { Text = Loc.GetString("station-music-choose") };
        _upload = new Button { Text = Loc.GetString("station-music-share") };
        row.AddChild(_choose);
        row.AddChild(_upload);
        _choose.OnPressed += async _ => await system.SelectFile(jukebox);
        _upload.OnPressed += _ => system.Upload(jukebox);
        _status = new Label();
        layout.AddChild(_status);
        Refresh();
    }

    private void Refresh()
    {
        _choose.Disabled = !_system.CanSelect(_jukebox);
        _upload.Disabled = !_system.CanUpload(_jukebox);
        var status = _system.Status(_jukebox);
        _status.Visible = status is not StationMusicResult.Idle and not StationMusicResult.Stopped;
        if (_status.Visible)
            _status.Text = Loc.GetString("station-music-status-" + status.ToString().ToLowerInvariant());
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();
        _system.Changed += Refresh;
        Refresh();
    }

    protected override void ExitedTree()
    {
        _system.Changed -= Refresh;
        base.ExitedTree();
    }
}