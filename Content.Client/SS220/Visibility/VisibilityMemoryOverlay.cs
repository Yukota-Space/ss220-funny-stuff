// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client.SS220.Visibility;

internal sealed class VisibilityMemoryOverlay : Overlay
{
    [Dependency] private readonly IClyde _clyde = default!;
    [Dependency] private readonly IEntityManager _entities = default!;
    [Dependency] private readonly IMapManager _maps = default!;
    [Dependency] private readonly IPlayerManager _players = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;
    [Dependency] private readonly IGameTiming _timing = default!;

    private static readonly ProtoId<ShaderPrototype> PlainShader = "unshaded";
    private static readonly ProtoId<ShaderPrototype> RestoreShader = "SS220VisibilityMemoryRestore";
    private static readonly ProtoId<ShaderPrototype> PackShader = "SS220VisibilityMemoryPack";
    private static readonly ProtoId<ShaderPrototype> BitsShader = "SS220VisibilityMemoryBits";
    private static readonly ProtoId<ShaderPrototype> StencilShader = "SS220VisibilityMemoryStencil";
    private static readonly ProtoId<ShaderPrototype> CaptureShader = "SS220VisibilityMemoryCapture";
    private static readonly ProtoId<ShaderPrototype> RecallShader = "SS220VisibilityMemoryRecall";

    internal static readonly ProtoId<ShaderPrototype> FogShader = "SS220VisibilityMemoryFog";
    private static readonly ProtoId<ShaderPrototype> EraseShader = "SS220VisibilityMemoryErase";

    private const int MaxFramePixels = 6 * 1024 * 1024;
    private static readonly TimeSpan SmallFrameInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LargeFrameInterval = TimeSpan.FromMilliseconds(200);
    private List<Entity<MapGridComponent>> _intersecting = new();
    private readonly SS220VisibilityObserverSystem _observer;
    private readonly SharedTransformSystem _transform;
    private readonly SharedMapSystem _map;
    private readonly ShaderInstance _plain;
    private readonly ShaderInstance _erase;
    private readonly ShaderInstance _fog;
    private readonly ShaderInstance _copy;
    private readonly ShaderInstance _pack;
    private readonly ShaderInstance[] _readBits = new ShaderInstance[8];
    private readonly ShaderInstance[] _clearBits = new ShaderInstance[8];
    private readonly ShaderInstance _restore;
    private readonly ShaderInstance _capture;
    private readonly ShaderInstance _recall;
    private IClydeViewport? _viewport;
    private SS220VisibilityScope _scope;
    private EntityUid? _anchor;
    private IRenderTexture? _staticFrame;
    private IRenderTexture? _originalFrame;
    private VisibilityMemoryAtlas? _atlas;
    private TimeSpan _nextObservation;
    private Matrix3x2 _preparedProjection;
    private uint? _preparedFrame;
    private bool _backupRequested;

    public override bool RequestScreenTexture => _backupRequested;

    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowEntities | OverlaySpace.WorldSpace;

    public VisibilityMemoryOverlay(SS220VisibilityObserverSystem observer)
    {
        IoCManager.InjectDependencies(this);
        _observer = observer;
        _transform = _entities.System<SharedTransformSystem>();
        _map = _entities.System<SharedMapSystem>();

        _plain = _prototypes.Index(PlainShader).Instance();
        _erase = _prototypes.Index(EraseShader).Instance();
        _fog = Hidden(_prototypes.Index(FogShader));
        _copy = _prototypes.Index(RestoreShader).InstanceUnique();
        _pack = _prototypes.Index(PackShader).InstanceUnique();
        _restore = _prototypes.Index(RestoreShader).InstanceUnique();
        _restore.Stencil = new StencilParameters
        {
            Enabled = true, Ref = 255, WriteMask = 255, Func = StencilFunc.Always, Op = StencilOp.Replace,
        };
        var read = _prototypes.Index(BitsShader);
        var clear = _prototypes.Index(StencilShader);
        for (var i = 0; i < _readBits.Length; i++)
        {
            var bit = 1 << i;
            var channel = i < 3 ? Vector3.UnitX : i < 6 ? Vector3.UnitY : Vector3.UnitZ;
            var reader = _readBits[i] = read.InstanceUnique();
            reader.Stencil = new StencilParameters
            {
                Enabled = true, Ref = bit, ReadMask = bit, WriteMask = 0, Func = StencilFunc.Equal, Op = StencilOp.Keep,
            };
            reader.SetParameter("Weight", channel * ((1 << (i % 3)) / 8f));
            var writer = _clearBits[i] = clear.InstanceUnique();
            writer.Stencil = new StencilParameters
            {
                Enabled = true, Ref = 0, WriteMask = bit, Func = StencilFunc.Always, Op = StencilOp.Zero,
            };
            writer.SetParameter("Bit", (float) bit);
        }
        _capture = _prototypes.Index(CaptureShader).InstanceUnique();
        _recall = Hidden(_prototypes.Index(RecallShader));
        ZIndex = int.MinValue;
        observer.Invalidated += Reset;
    }

    private static ShaderInstance Hidden(ShaderPrototype prototype)
    {
        var shader = prototype.InstanceUnique();
        shader.Stencil = new StencilParameters
        {
            Enabled = true,
            Ref = 1,
            ReadMask = 255,
            WriteMask = 0,
            Func = StencilFunc.Equal,
            Op = StencilOp.Keep,
        };
        return shader;
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        if (!_observer.IsPrimaryViewport(args.Viewport))
            return false;
        _backupRequested = args.Space == OverlaySpace.WorldSpace && _preparedFrame == _timing.CurFrame &&
            _viewport == args.Viewport && _preparedProjection == args.Viewport.GetWorldToLocalMatrix();
        return true;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var viewport = args.Viewport;
        if (!_observer.IsPrimaryViewport(viewport))
            return;

        if (!_observer.TryGetScope(viewport, out var scope) ||
            _players.LocalEntity is not { } viewer ||
            !_entities.TryGetComponent<TransformComponent>(viewer, out var transform) ||
            viewport.Size.X <= 0 || viewport.Size.Y <= 0)
        {
            // A blink, flash or temporary camera must not erase the player's map.
            // Attachment, round, viewport and coordinate-frame changes still invalidate it.
            _preparedFrame = null;
            _backupRequested = false;
            return;
        }

        // A moving observer's grid is a valid coordinate frame; never follow the current position of a hidden remote grid.
        var anchor = transform.GridUid;
        if (_viewport != viewport || !_scope.Equals(scope) || _anchor != anchor)
        {
            Reset();
            _viewport = viewport;
            _scope = scope;
            _anchor = anchor;
            viewport.ClearCachedResources += OnViewportCleared;
        }

        var anchorToMap = anchor is { } grid ? _transform.GetWorldMatrix(grid) : Matrix3x2.Identity;
        if (!Matrix3x2.Invert(anchorToMap, out var mapToAnchor))
            return;

        var localBounds = mapToAnchor.TransformBox(args.WorldBounds);
        if ((long) viewport.Size.X * viewport.Size.Y > MaxFramePixels || !VisibilityMemoryAtlas.IsSupportedView(localBounds))
        {
            _preparedFrame = null;
            if (args.Space == OverlaySpace.WorldSpace)
                DrawFog(args);
            return;
        }

        if (args.Space == OverlaySpace.WorldSpaceBelowEntities)
        {
            _preparedFrame = null;
            if (_timing.RealTime < _nextObservation)
                return;

            var large = (long) viewport.Size.X * viewport.Size.Y > 1_500_000;
            _nextObservation = _timing.RealTime + (large ? LargeFrameInterval : SmallFrameInterval);
            PrepareStaticFrame(args);
            return;
        }

        if (_preparedFrame == _timing.CurFrame && _preparedProjection == viewport.GetWorldToLocalMatrix())
        {
            _preparedFrame = null;
            if (ScreenTexture is { } original && _backupRequested)
                Observe(args, localBounds, anchorToMap, original);
        }

        DrawFog(args);
        _atlas?.Recall(args.WorldHandle, localBounds, anchorToMap, _recall);
    }

    private void DrawFog(in OverlayDrawArgs args)
    {
        var world = args.WorldHandle;
        world.SetTransform(Matrix3x2.Identity);
        world.UseShader(_fog);
        world.DrawRect(args.WorldAABB.Enlarged(1f), Color.White);
        world.UseShader(null);
    }

    private void PrepareStaticFrame(in OverlayDrawArgs args)
    {
        var viewport = args.Viewport;
        var render = args.RenderHandle;
        var worldBounds = args.WorldBounds;
        var root = _anchor ?? args.MapUid;
        var mapId = args.MapId;
        if (_staticFrame?.Size != viewport.Size || _originalFrame?.Size != viewport.Size)
        {
            _staticFrame?.Dispose();
            _originalFrame?.Dispose();
            var format = new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb);
            _staticFrame = _clyde.CreateRenderTarget(viewport.Size, format, name: "SS220 static observation");
            _originalFrame = _clyde.CreateRenderTarget(viewport.Size, format, name: "SS220 original FOV");
        }

        var projection = viewport.GetWorldToLocalMatrix();
        var handle = render.DrawingHandleWorld;
        _copy.SetParameter("OriginalFrame", viewport.RenderTarget.Texture);
        Exception? failure = null;
        render.RenderInRenderTarget(_staticFrame, () =>
        {
            // Clyde restores its target after the callback returns; don't unwind its state on a missing sprite.
            try
            {
                handle.UseShader(_copy);
                if (_entities.TryGetComponent<MapGridComponent>(root, out var grid))
                {
                    handle.SetTransform(_transform.GetWorldMatrix(root) * projection);
                    var tiles = _map.GetTilesEnumerator(root, grid, worldBounds);
                    var size = new Vector2(grid.TileSize);
                    while (tiles.MoveNext(out var tile))
                        handle.DrawRect(Box2.FromDimensions((Vector2) tile.GridIndices * size, size), Color.White);
                }
                handle.UseShader(null);
                handle.SetTransform(Matrix3x2.Identity);
                _observer.DrawStaticSprites(render, viewport, worldBounds, _erase);
                // The native grid pass is already composited. Where a foreign moving grid overlaps ours,
                // skip the whole overlap rather than accidentally remembering its floor at our coordinates.
                handle.UseShader(_erase);
                _intersecting.Clear();
                _maps.FindGridsIntersecting(mapId, worldBounds, ref _intersecting, approx: true, includeMap: false);
                foreach (var other in _intersecting)
                {
                    if (other.Owner == root)
                        continue;
                    handle.SetTransform(_transform.GetWorldMatrix(other.Owner) * projection);
                    handle.DrawRect(other.Comp.LocalAABB, Color.Black);
                }
                _intersecting.Clear();
                handle.SetTransform(Matrix3x2.Identity);
                handle.UseShader(null);
            }
            catch (Exception e)
            {
                failure = e;
            }
        }, Color.Transparent);

        if (failure != null)
            throw new InvalidOperationException("Failed to prepare static visibility memory.", failure);

        _preparedProjection = projection;
        _preparedFrame = _timing.CurFrame;
    }

    private void Observe(in OverlayDrawArgs args, Box2 bounds, Matrix3x2 anchorToMap, Texture original)
    {
        var viewport = args.Viewport;
        var source = _staticFrame;
        var saved = _originalFrame;
        if (source == null || saved == null)
            return;

        var render = args.RenderHandle;
        var world = args.WorldHandle;
        var frameBounds = args.WorldAABB.Enlarged(1f);
        var screen = render.DrawingHandleScreen;
        var size = (Vector2) viewport.Size;
        var sourceTexture = viewport.RenderTarget.Texture;
        var center = bounds.Center;
        var origin = viewport.WorldToLocal(Vector2.Transform(center, anchorToMap));
        var dx = viewport.WorldToLocal(Vector2.Transform(center + Vector2.UnitX / VisibilityMemoryAtlas.TexelsPerMeter, anchorToMap)) - origin;
        var dy = viewport.WorldToLocal(Vector2.Transform(center + Vector2.UnitY / VisibilityMemoryAtlas.TexelsPerMeter, anchorToMap)) - origin;
        var radius = (Vector2.Abs(dx) + Vector2.Abs(dy)) * 0.5f;
        if (radius.X > 3f || radius.Y > 3f)
            return;

        _atlas ??= new VisibilityMemoryAtlas(_clyde);
        _pack.SetParameter("OriginalFrame", original);
        _pack.SetParameter("StencilDigits", sourceTexture);
        _restore.SetParameter("OriginalFrame", original);
        _capture.SetParameter("PackedFrame", saved.Texture);
        _capture.SetParameter("ViewSize", size);
        _capture.SetParameter("FootprintRadius", radius);
        foreach (var bit in _clearBits)
            bit.SetParameter("PackedFrame", saved.Texture);
        var packed = false;
        world.SetTransform(Matrix3x2.Identity);
        try
        {
            // Do not switch FBOs before this read: Clyde clears the parent stencil on every nested pop.
            // RGB stores three groups of bits in 1/8 increments, not an encoded screenshot of any actor.
            world.UseShader(_plain);
            world.DrawRect(frameBounds, Color.Black);
            foreach (var bit in _readBits)
            {
                world.UseShader(bit);
                world.DrawRect(frameBounds, Color.White);
            }

            // Native ScreenTexture is borrowed only within this synchronous overlay. No other overlay can
            // request a copy here. Pack to an owned resource at the first possible target switch.
            render.RenderInRenderTarget(saved, () =>
            {
                screen.SetTransform(Matrix3x2.Identity);
                screen.UseShader(_pack);
                screen.DrawTextureRect(original, UIBox2.FromDimensions(Vector2.Zero, size));
                screen.UseShader(null);
            }, null);
            packed = true;
            _observer.MaskNativeWallCorners(render, viewport, source, _erase);
            _atlas.Observe(render, viewport, bounds, anchorToMap, source.Texture, _erase, _capture);
        }
        finally
        {
            world.SetTransform(Matrix3x2.Identity);
            // Before the first target switch the original stencil is still intact. If packing failed,
            // restore only color; never use partial data to change the stencil or to display memory.
            if (!packed)
                _copy.SetParameter("OriginalFrame", original);
            world.UseShader(packed ? _restore : _copy);
            world.DrawTextureRect(original, frameBounds);
            if (packed)
            {
                foreach (var bit in _clearBits)
                {
                    world.UseShader(bit);
                    world.DrawRect(frameBounds, Color.White);
                }
            }
            world.UseShader(null);
        }
    }

    private void OnViewportCleared(ClearCachedViewportResourcesEvent ev) => Reset();

    private void Reset()
    {
        if (_viewport != null)
            _viewport.ClearCachedResources -= OnViewportCleared;
        _viewport = null;
        _intersecting.Clear();
        _scope = default;
        _anchor = null;
        _preparedFrame = null;
        _nextObservation = TimeSpan.Zero;
        _staticFrame?.Dispose();
        _originalFrame?.Dispose();
        _atlas?.Dispose();
        _staticFrame = null;
        _originalFrame = null;
        _atlas = null;
    }

    protected override void DisposeBehavior()
    {
        _observer.Invalidated -= Reset;
        Reset();
        _fog.Dispose();
        _copy.Dispose();
        _pack.Dispose();
        foreach (var bit in _readBits)
            bit.Dispose();
        foreach (var bit in _clearBits)
            bit.Dispose();
        _restore.Dispose();
        _capture.Dispose();
        _recall.Dispose();
        base.DisposeBehavior();
    }
}