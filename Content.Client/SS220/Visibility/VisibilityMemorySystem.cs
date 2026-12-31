// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.SS220.CCVars;
using Robust.Client.Graphics;
using Robust.Shared.Configuration;
using Robust.Shared.Prototypes;

namespace Content.Client.SS220.Visibility;

public sealed class VisibilityMemorySystem : EntitySystem
{
    [Dependency] private readonly IConfigurationManager _config = default!;
    [Dependency] private readonly IOverlayManager _overlays = default!;
    [Dependency] private readonly SS220VisibilityObserverSystem _observer = default!;

    private VisibilityMemoryOverlay? _overlay;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(_ => _overlay?.InvalidateArt());
        _config.OnValueChanged(CCVars220.VisibilityMemoryEnabled, SetEnabled, true);
    }

    public override void Shutdown()
    {
        _config.UnsubValueChanged(CCVars220.VisibilityMemoryEnabled, SetEnabled);
        SetEnabled(false);
        base.Shutdown();
    }

    private void SetEnabled(bool enabled)
    {
        if (enabled && _overlay == null)
        {
            _overlay = new VisibilityMemoryOverlay(_observer);
            _overlays.AddOverlay(_overlay);
        }
        else if (!enabled && _overlay != null)
        {
            _overlays.RemoveOverlay(_overlay);
            _overlay.Dispose();
            _overlay = null;
        }
    }
}