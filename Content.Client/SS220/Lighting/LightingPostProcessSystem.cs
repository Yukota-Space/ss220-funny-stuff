// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt
using Content.Shared.SS220.CCVars;
using Robust.Client.Graphics;
using Robust.Shared.Configuration;

namespace Content.Client.SS220.Lighting;

public sealed class LightingPostProcessSystem : EntitySystem
{
    [Dependency] private readonly IOverlayManager _overlayManager = default!;
    [Dependency] private readonly IConfigurationManager _cfg = default!;

    private LightingPostProcessOverlay _overlay = default!;

    public override void Initialize()
    {
        base.Initialize();

        _overlay = new LightingPostProcessOverlay();
        _cfg.OnValueChanged(CCVars220.LightingPostProcessEnabled, SetOverlayEnabled, true);
    }

    private void SetOverlayEnabled(bool enabled)
    {
        var hasOverlay = _overlayManager.HasOverlay<LightingPostProcessOverlay>();

        if (enabled)
        {
            if (!hasOverlay)
                _overlayManager.AddOverlay(_overlay);
        }
        else
        {
            if (hasOverlay)
                _overlayManager.RemoveOverlay(_overlay);
        }
    }

    public override void Shutdown()
    {
        base.Shutdown();
        SetOverlayEnabled(false);
        _cfg.UnsubValueChanged(CCVars220.LightingPostProcessEnabled, SetOverlayEnabled);
        _overlay.Dispose();
    }
}
