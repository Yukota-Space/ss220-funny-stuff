// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Maps;
using Content.Shared.SS220.CCVars;
using Content.Shared.SS220.Lighting;
using Robust.Client.Graphics;
using Robust.Shared.Configuration;
using Robust.Shared.Prototypes;

namespace Content.Client.SS220.Lighting;

public sealed partial class NormalMapSystem : EntitySystem
{
    [Dependency] private readonly IConfigurationManager _config = default!;
    [Dependency] private readonly IOverlayManager _overlays = default!;

    private TileNormalMapOverlay? _overlay;
    private StationPropNormalOverlay? _propOverlay;

    public override void Initialize()
    {
        base.Initialize();
        InitializeSprites();
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(OnReload);
        _config.OnValueChanged(CCVars220.NormalMapsEnabled, SetEnabled, true);
    }

    public override void Shutdown()
    {
        _config.UnsubValueChanged(CCVars220.NormalMapsEnabled, SetEnabled);
        SetEnabled(false);
        base.Shutdown();
    }

    private void OnReload(PrototypesReloadedEventArgs args)
    {
        if (args.WasModified<TileNormalMapPrototype>() || args.WasModified<ContentTileDefinition>() ||
            args.WasModified<ShaderPrototype>())
            _overlay?.Invalidate();

        if (args.WasModified<SpriteNormalAtlasPrototype>() || args.WasModified<ShaderPrototype>())
            _propOverlay?.Invalidate();

        if (_spritesEnabled && args.WasModified<ShaderPrototype>())
        {
            SetSpritesEnabled(false);
            SetSpritesEnabled(true);
        }
    }

    private void SetEnabled(bool enabled)
    {
        SetSpritesEnabled(enabled);
        if (enabled && _overlay == null)
        {
            _overlay = new TileNormalMapOverlay();
            _overlays.AddOverlay(_overlay);
            _propOverlay = new StationPropNormalOverlay();
            _overlays.AddOverlay(_propOverlay);
        }
        else if (!enabled && _overlay != null)
        {
            _overlays.RemoveOverlay(_overlay);
            _overlay.Dispose();
            _overlay = null;
            if (_propOverlay != null)
            {
                _overlays.RemoveOverlay(_propOverlay);
                _propOverlay.Dispose();
                _propOverlay = null;
            }
        }
    }
}
