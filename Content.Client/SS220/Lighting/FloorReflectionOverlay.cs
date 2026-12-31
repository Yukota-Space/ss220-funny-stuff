// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Client.Outline;
using Content.Client.SS220.Visibility;
using Content.Shared.SS220.Lighting;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client.SS220.Lighting;

internal sealed class FloorReflectionOverlay : Overlay
{
    [Dependency] private readonly IClyde _clyde = default!;
    [Dependency] private readonly IEntityManager _entities = default!;
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly IMapManager _maps = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;
    [Dependency] private readonly ITileDefinitionManager _tiles = default!;

    private static readonly ProtoId<ShaderPrototype> CopyShader = "SS220VisibilityMemoryRestore";
    private static readonly ProtoId<ShaderPrototype> ReflectionShader = "SS220FloorReflection";

    private const int MaxFramePixels = 4 * 1024 * 1024;
    private const int MaxViewTiles = 4096;
    private readonly SS220VisibilityObserverSystem _observer;
    private readonly InteractionOutlineSystem _outlines;
    private readonly SpriteSystem _sprites;
    private readonly SharedMapSystem _map;
    private readonly SharedTransformSystem _transform;
    private readonly ShaderInstance _copy;
    private readonly ShaderInstance _reflection;
    private readonly Dictionary<int, float> _materials = new();
    private readonly List<(Box2 Bounds, Color Tint)> _strips = new();
    private List<Entity<MapGridComponent>> _grids = new();
    private readonly List<Box2> _overlap = new();

    private IClydeViewport? _viewport;
    private IRenderTexture? _ground;
    private IRenderTexture? _selection;
    private Matrix3x2 _projection;
    private Matrix3x2 _gridToWorld;
    private uint? _prepared;
    private float _stride;
    public float Intensity { get; set; } = 1f;
    public bool HasOpaqueBlackMask { get; set; }

    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowEntities | OverlaySpace.WorldSpace;
    public override bool RequestScreenTexture => _prepared.HasValue;

    public FloorReflectionOverlay(SS220VisibilityObserverSystem observer)
    {
        IoCManager.InjectDependencies(this);
        _observer = observer;
        _outlines = _entities.System<InteractionOutlineSystem>();
        _sprites = _entities.System<SpriteSystem>();
        _map = _entities.System<SharedMapSystem>();
        _transform = _entities.System<SharedTransformSystem>();
        _copy = _prototypes.Index(CopyShader).InstanceUnique();
        _reflection = _prototypes.Index(ReflectionShader).InstanceUnique();
        _reflection.Stencil = new StencilParameters
        {
            Enabled = true, Ref = 1, ReadMask = 255, WriteMask = 0,
            Func = StencilFunc.NotEqual, Op = StencilOp.Keep,
        };
        // Read the native FOV result before the optional static-memory overlay.
        ZIndex = int.MinValue;
        ReloadMaterials();
    }

    public void ReloadMaterials()
    {
        _materials.Clear();
        foreach (var material in _prototypes.EnumeratePrototypes<FloorReflectionMaterialPrototype>())
        {
            var opacity = Math.Clamp(material.Reflectivity, 0f, 1f);
            if (opacity <= 0f || !float.IsFinite(opacity))
                continue;
            foreach (var id in material.Tiles)
            {
                if (_tiles.TryGetDefinition(id, out var def))
                    _materials[def.TileId] = opacity;
            }
        }
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        if (Intensity <= 0f || !_observer.IsPrimaryViewport(args.Viewport))
            return false;

        if (args.Space == OverlaySpace.WorldSpace)
            return _prepared == _timing.CurFrame && ReferenceEquals(_viewport, args.Viewport) &&
                _projection == args.Viewport.GetWorldToLocalMatrix();

        _prepared = null;
        if (!HasOpaqueBlackMask || !_observer.TryGetScope(args.Viewport, out var scope) ||
            !_entities.TryGetComponent<TransformComponent>(scope.Observer, out var xform) ||
            xform.GridUid is not { } ownGrid || !_entities.TryGetComponent<MapGridComponent>(ownGrid, out var grid))
            return false;

        var size = args.Viewport.Size;
        if (size.X <= 0 || size.Y <= 0 || (long) size.X * size.Y > MaxFramePixels)
            return false;

        _projection = args.Viewport.GetWorldToLocalMatrix();
        _gridToWorld = _transform.GetWorldMatrix(ownGrid);
        var gridToScreen = _gridToWorld * _projection;
        var pixelsPerTile = MathF.Min(Vector2.TransformNormal(Vector2.UnitX, gridToScreen).Length(),
            Vector2.TransformNormal(Vector2.UnitY, gridToScreen).Length()) * grid.TileSize;
        if (pixelsPerTile < 12 || !Matrix3x2.Invert(_gridToWorld, out var worldToGrid))
            return false;
        _stride = Math.Clamp(pixelsPerTile, 12f, 120f) / 6f;

        var bounds = worldToGrid.TransformBox(args.WorldBounds);
        var tileSize = grid.TileSize;
        var low = Vector2.Max(bounds.BottomLeft, grid.LocalAABB.BottomLeft) / tileSize;
        var high = Vector2.Min(bounds.TopRight, grid.LocalAABB.TopRight) / tileSize;
        var left = (int) MathF.Floor(low.X);
        var bottom = (int) MathF.Floor(low.Y);
        var right = (int) MathF.Ceiling(high.X);
        var top = (int) MathF.Ceiling(high.Y);
        if (left >= right || bottom >= top || (long) (right - left) * (top - bottom) > MaxViewTiles)
            return false;

        _overlap.Clear();
        _grids.Clear();
        _maps.FindGridsIntersecting(args.MapId, args.WorldBounds, ref _grids, approx: true, includeMap: false);
        foreach (var other in _grids)
        {
            if (other.Owner != ownGrid)
                _overlap.Add((_transform.GetWorldMatrix(other.Owner) * worldToGrid).TransformBox(other.Comp.LocalAABB));
        }

        _strips.Clear();
        for (var y = bottom; y < top; y++)
        {
            var runStart = left;
            var opacity = 0f;
            for (var x = left; x <= right; x++)
            {
                var next = 0f;
                if (x < right)
                {
                    var tile = _map.GetTileRef(ownGrid, grid, new Vector2i(x, y)).Tile;
                    _materials.TryGetValue(tile.TypeId, out next);
                    if (next > 0 && _overlap.Count != 0)
                    {
                        var cell = Box2.FromDimensions(new Vector2(x, y) * tileSize, new Vector2(tileSize));
                        foreach (var other in _overlap)
                        {
                            if (cell.Intersects(other))
                            {
                                next = 0;
                                break;
                            }
                        }
                    }
                }

                if (opacity == next)
                    continue;
                if (opacity > 0)
                {
                    var strip = new Box2(runStart * tileSize, y * tileSize, x * tileSize, (y + 1) * tileSize);
                    _strips.Add((strip, Color.White.WithAlpha(opacity)));
                }
                runStart = x;
                opacity = next;
            }
        }
        return _strips.Count > 0;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var vp = args.Viewport;
        if (args.Space == OverlaySpace.WorldSpaceBelowEntities)
        {
            if (!ReferenceEquals(_viewport, vp) || _ground?.Size != vp.Size)
            {
                ResetTarget();
                _ground = _clyde.CreateRenderTarget(vp.Size, RenderTargetColorFormat.Rgba8Srgb,
                    name: "SS220 reflection floor");
                _viewport = vp;
                vp.ClearCachedResources += OnViewportCleared;
            }

            var render = args.RenderHandle;
            var ground = _ground!;
            var rect = UIBox2.FromDimensions(Vector2.Zero, (Vector2) vp.Size);
            _copy.SetParameter("OriginalFrame", vp.RenderTarget.Texture);
            Exception? error = null;
            render.RenderInRenderTarget(ground, () =>
            {
                var screen = render.DrawingHandleScreen;
                try
                {
                    screen.SetTransform(Matrix3x2.Identity);
                    screen.UseShader(_copy);
                    screen.DrawRect(rect, Color.White);
                }
                catch (Exception e)
                {
                    error = e;
                }
                finally
                {
                    screen.UseShader(null);
                }
            }, null);
            if (error != null)
                throw new InvalidOperationException("Floor reflection capture failed.", error);
            _prepared = _timing.CurFrame;
            return;
        }

        _prepared = null;
        if (ScreenTexture == null || _ground == null)
            return;
        PrepareOutlineMask(args.RenderHandle, vp);
        _reflection.SetParameter("Scene", ScreenTexture);
        _reflection.SetParameter("Ground", _ground.Texture);
        _reflection.SetParameter("Strength", Intensity);
        _reflection.SetParameter("Stride", _stride);
        _reflection.SetParameter("Reach", _stride * 6f);
        var handle = args.WorldHandle;
        handle.SetTransform(_gridToWorld);
        handle.UseShader(_reflection);
        foreach (var (bounds, tint) in _strips)
            handle.DrawRect(bounds, tint);
        handle.UseShader(null);
        handle.SetTransform(Matrix3x2.Identity);
    }

    // The world framebuffer already contains the hover outline: Clyde applies the sprite's
    // PostShader inside the entity loop. DrawEntity renders the same layers *without* the
    // post shader. A cropped alpha mask lets the reflection shader ignore only its UI fringe.
    private void PrepareOutlineMask(IRenderHandle render, IClydeViewport vp)
    {
        _reflection.SetParameter("OutlineWidth", 0f);
        _reflection.SetParameter("OutlineMask", Texture.White);
        if (vp.Eye is not { } eye || !_outlines.TryGetHoveredOutline(out var uid, out var width) ||
            !_entities.TryGetComponent<SpriteComponent>(uid, out var sprite) ||
            !_entities.TryGetComponent<TransformComponent>(uid, out var xform) ||
            !sprite.Visible || sprite.ContainerOccluded || xform.MapID != eye.Position.MapId)
            return;

        var (pos, rot) = _transform.GetWorldPositionRotation(xform);
        var bounds = _projection.TransformBox(_sprites.CalculateBounds((uid, sprite), pos, rot, eye.Rotation));
        var padding = width + 2;
        var left = Math.Max(-padding, (int) MathF.Floor(bounds.Left) - padding);
        var top = Math.Max(-padding, (int) MathF.Floor(bounds.Bottom) - padding);
        var right = Math.Min(vp.Size.X + padding, (int) MathF.Ceiling(bounds.Right) + padding);
        var bottom = Math.Min(vp.Size.Y + padding, (int) MathF.Ceiling(bounds.Top) + padding);
        if (right <= left || bottom <= top)
            return;

        // Bucket sizes to avoid allocating on every change in hairstyle, animation or zoom.
        var size = new Vector2i((right - left + 31) / 32 * 32, (bottom - top + 31) / 32 * 32);
        if (_selection == null || _selection.Size.X < size.X || _selection.Size.Y < size.Y)
        {
            _selection?.Dispose();
            _selection = _clyde.CreateRenderTarget(size, RenderTargetColorFormat.Rgba8,
                name: "SS220 reflection outline coverage");
        }

        var mask = _selection;
        var center = vp.WorldToLocal(pos) - new Vector2(left, top);
        var scale = eye.Scale * vp.RenderScale;
        Exception? error = null;
        render.RenderInRenderTarget(mask, () =>
        {
            try
            {
                render.DrawingHandleScreen.SetTransform(Matrix3x2.Identity);
                render.DrawingHandleScreen.UseShader(null);
                render.DrawEntity(uid, center, scale, rot + eye.Rotation, Angle.Zero,
                    sprite.EnableDirectionOverride ? sprite.DirectionOverride : null, sprite, xform, _transform);
            }
            catch (Exception e)
            {
                error = e;
            }
        }, Color.Transparent);
        if (error != null)
            throw new InvalidOperationException("Floor reflection outline capture failed.", error);

        _reflection.SetParameter("OutlineMask", mask.Texture);
        _reflection.SetParameter("MaskSize", (Vector2) mask.Size);
        _reflection.SetParameter("MaskOrigin", new Vector2(left, vp.Size.Y - top - mask.Size.Y));
        _reflection.SetParameter("OutlineWidth", (float) width);
    }

    private void OnViewportCleared(ClearCachedViewportResourcesEvent ev) => ResetTarget();

    private void ResetTarget()
    {
        _prepared = null;
        if (_viewport != null)
            _viewport.ClearCachedResources -= OnViewportCleared;
        _viewport = null;
        _ground?.Dispose();
        _ground = null;
        _selection?.Dispose();
        _selection = null;
    }

    protected override void DisposeBehavior()
    {
        ResetTarget();
        _copy.Dispose();
        _reflection.Dispose();
        base.DisposeBehavior();
    }
}
