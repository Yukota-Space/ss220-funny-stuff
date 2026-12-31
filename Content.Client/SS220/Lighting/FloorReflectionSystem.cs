// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Client.SS220.Visibility;
using Content.Shared.Maps;
using Content.Shared.SS220.CCVars;
using Content.Shared.SS220.Lighting;
using Robust.Client.Graphics;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Prototypes;

namespace Content.Client.SS220.Lighting;

public sealed class FloorReflectionSystem : EntitySystem
{
    [Dependency] private readonly IConfigurationManager _config = default!;
    [Dependency] private readonly IOverlayManager _overlays = default!;
    [Dependency] private readonly SS220VisibilityObserverSystem _observer = default!;

    private FloorReflectionOverlay? _overlay;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(OnReload);
        _config.OnValueChanged(CVars.RenderFOVColor, UpdateMask);
        _config.OnValueChanged(CCVars220.FloorReflectionIntensity, UpdateIntensity);
        _config.OnValueChanged(CCVars220.FloorReflections, UpdateEnabled, true);
    }

    public override void Shutdown()
    {
        _config.UnsubValueChanged(CVars.RenderFOVColor, UpdateMask);
        _config.UnsubValueChanged(CCVars220.FloorReflections, UpdateEnabled);
        _config.UnsubValueChanged(CCVars220.FloorReflectionIntensity, UpdateIntensity);
        UpdateEnabled(false);
        base.Shutdown();
    }

    private void OnReload(PrototypesReloadedEventArgs args)
    {
        if (args.WasModified<ContentTileDefinition>() || args.WasModified<FloorReflectionMaterialPrototype>())
            _overlay?.ReloadMaterials();
    }

    private void UpdateMask(string color)
    {
        if (_overlay != null)
            _overlay.HasOpaqueBlackMask = Color.TryParse(color, out var parsed) && parsed.Equals(Color.Black);
    }

    private void UpdateIntensity(float value)
    {
        if (_overlay != null)
            _overlay.Intensity = float.IsFinite(value) ? Math.Clamp(value, 0f, 2f) : 1f;
    }

    private void UpdateEnabled(bool enabled)
    {
        if (enabled && _overlay == null)
        {
            _overlay = new FloorReflectionOverlay(_observer);
            UpdateIntensity(_config.GetCVar(CCVars220.FloorReflectionIntensity));
            UpdateMask(_config.GetCVar(CVars.RenderFOVColor));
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
