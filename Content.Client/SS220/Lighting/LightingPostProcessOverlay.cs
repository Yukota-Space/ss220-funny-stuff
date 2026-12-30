// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt
using System.Numerics;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;

namespace Content.Client.SS220.Lighting;

/// <summary>
/// Composites scene highlights, local shadow contrast, and a light-map-aware halo before the FOV pass.
/// </summary>
public sealed class LightingPostProcessOverlay : Overlay
{
    [Dependency] private readonly IEntityManager _entities = default!;
    [Dependency] private readonly ILightManager _lights = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;

    private static readonly ProtoId<ShaderPrototype> ShaderId = "LightingPostProcess";

    private readonly ShaderInstance _shader;

    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowFOV;
    public override bool RequestScreenTexture => true;

    public LightingPostProcessOverlay()
    {
        IoCManager.InjectDependencies(this);
        _shader = _prototypes.Index(ShaderId).InstanceUnique();
        ZIndex = -2; // Draws before night vision tinting and status icon overlays.
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        return _lights.Enabled && _lights.DrawLighting && args.Viewport.Eye is { DrawLight: true }
            && _entities.TryGetComponent<MapComponent>(args.MapUid, out var map) && map.LightingEnabled
            && args.Viewport.Size.X > 0 && args.Viewport.Size.Y > 0;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (ScreenTexture == null || args.Viewport.Eye == null)
            return;

        var viewport = args.Viewport;
        var lightTarget = viewport.LightRenderTarget;
        if (lightTarget.Size.X <= 0 || lightTarget.Size.Y <= 0)
            return;

        var screenSize = viewport.Size;

        _shader.SetParameter("SCREEN_TEXTURE", ScreenTexture);
        _shader.SetParameter("LIGHT_TEXTURE", lightTarget.Texture);
        _shader.SetParameter("LightPixelSize", new Vector2(1f / lightTarget.Size.X, 1f / lightTarget.Size.Y));
        var aspect = screenSize.X / (float) screenSize.Y;
        _shader.SetParameter("Aspect", aspect);
        _shader.SetParameter("BloomScale", new Vector2(0.046f / aspect, 0.046f));

        var handle = args.WorldHandle;
        handle.UseShader(_shader);
        handle.DrawRect(args.WorldBounds, Color.White);
        handle.UseShader(null);
    }

    protected override void DisposeBehavior()
    {
        _shader.Dispose();
        base.DisposeBehavior();
    }
}
