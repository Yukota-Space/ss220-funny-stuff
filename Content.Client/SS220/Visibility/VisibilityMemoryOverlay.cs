// c SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Shared.Body;
using Content.Shared.Mobs.Components;
using Content.Shared.SS220.CustomFoV;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Client.SS220.Visibility;

internal sealed class VisibilityMemoryOverlay : Overlay
{
    [Dependency] private readonly IEntityManager _entities = default!;
    [Dependency] private readonly IComponentFactory _components = default!;
    [Dependency] private readonly ITileDefinitionManager _tileTypes = default!;
    [Dependency] private readonly IResourceCache _resources = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;

    private static readonly ProtoId<ShaderPrototype> Unshaded = "unshaded";
    private static readonly Color TerrainInShadow = new(0.64f, 0.64f, 0.64f);
    private const int MaxViewCells = 4096;

    private readonly SS220VisibilityObserverSystem _observer;
    private readonly SharedTransformSystem _transform;
    private readonly SharedMapSystem _map;
    private readonly SpriteSystem _sprites;
    private readonly ShaderInstance _hidden;
    // Only immutable art is cached. No cell, entity, screen image or observed state survives the draw.
    private readonly Dictionary<int, TileArt> _tileArt = new();
    private readonly Dictionary<EntityPrototype, Texture?> _wallArt = new();
    private readonly record struct TileArt(Texture? Strip, bool RotateMirror);

    public override OverlaySpace Space => OverlaySpace.WorldSpace;

    public VisibilityMemoryOverlay(SS220VisibilityObserverSystem observer)
    {
        IoCManager.InjectDependencies(this);
        _observer = observer;
        _transform = _entities.System<SharedTransformSystem>();
        _map = _entities.System<SharedMapSystem>();
        _sprites = _entities.System<SpriteSystem>();
        _hidden = _prototypes.Index(Unshaded).InstanceUnique();
        _hidden.Stencil = new StencilParameters
        {
            Enabled = true, Ref = 1, ReadMask = 255, WriteMask = 0,
            Func = StencilFunc.Equal, Op = StencilOp.Keep,
        };
        // After reflections. A hidden tile must never become their live color source.
        ZIndex = int.MinValue + 1;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (!_observer.TryGetScope(args.Viewport, out var scope) ||
            !_entities.TryGetComponent<TransformComponent>(scope.Observer, out var viewer))
            return;

        var handle = args.WorldHandle;
        handle.SetTransform(Matrix3x2.Identity);
        handle.UseShader(_hidden);
        try
        {
            // Do not lower the alpha of the actor framebuffer. First seal it completely, even
            // when a custom FOV color was configured, then modulate only structural source art.
            handle.DrawRect(args.WorldAABB.Enlarged(1f), Color.Black);
            if (viewer.GridUid is not { } root || !_entities.TryGetComponent<MapGridComponent>(root, out var grid))
                return;

            var gridToWorld = _transform.GetWorldMatrix(root);
            var bounds = _transform.GetInvWorldMatrix(root).TransformBox(args.WorldBounds);
            var bottom = Vector2.Max(bounds.BottomLeft, grid.LocalAABB.BottomLeft);
            var top = Vector2.Min(bounds.TopRight, grid.LocalAABB.TopRight);
            var size = (float) grid.TileSize;
            if (bottom.X >= top.X || bottom.Y >= top.Y || size <= 0f ||
                (MathF.Ceiling((top.X - bottom.X) / size) + 1) *
                (MathF.Ceiling((top.Y - bottom.Y) / size) + 1) > MaxViewCells)
                return;

            var wallQuery = _entities.GetEntityQuery<FoVOverlayComponent>();
            var spriteQuery = _entities.GetEntityQuery<SpriteComponent>();
            var xformQuery = _entities.GetEntityQuery<TransformComponent>();
            var metaQuery = _entities.GetEntityQuery<MetaDataComponent>();
            var bodyQuery = _entities.GetEntityQuery<BodyComponent>();
            var mobQuery = _entities.GetEntityQuery<MobStateComponent>();
            var actorQuery = _entities.GetEntityQuery<ActorComponent>();
            handle.SetTransform(gridToWorld);

            var tiles = _map.GetLocalTilesEnumerator(root, grid, new Box2(bottom, top));
            while (tiles.MoveNext(out var entry))
            {
                var position = (Vector2) entry.GridIndices * size;
                var cell = Box2.FromDimensions(position, new Vector2(size));
                var tile = entry.Tile;
                var art = GetTileArt(tile.TypeId);
                if (art.Strip is { } strip)
                {
                    var side = strip.Height;
                    var offset = tile.Variant * side;
                    if (side > 0 && offset + side <= strip.Width)
                    {
                        var frame = new UIBox2(offset, 0, offset + side, side);
                        var orientation = art.RotateMirror ? tile.RotationMirroring & 7 : 0;
                        if (orientation != 0)
                            handle.SetTransform(OrientationAt(orientation, cell.Center) * gridToWorld);
                        handle.DrawTextureRectRegion(strip, cell, TerrainInShadow, frame);
                        if (orientation != 0)
                            handle.SetTransform(gridToWorld);
                    }
                }

                var anchored = _map.GetAnchoredEntitiesEnumerator(root, grid, entry.GridIndices);
                while (anchored.MoveNext(out var anchoredId))
                {
                    var uid = anchoredId.Value;
                    if (!wallQuery.HasComponent(uid) || mobQuery.HasComponent(uid) ||
                        bodyQuery.HasComponent(uid) || actorQuery.HasComponent(uid) ||
                        !xformQuery.TryGetComponent(uid, out var xform) || !xform.Anchored || xform.ParentUid != root ||
                        !spriteQuery.TryGetComponent(uid, out var sprite) || !sprite.Visible || sprite.ContainerOccluded ||
                        sprite.DrawDepth != (int) Content.Shared.DrawDepth.DrawDepth.Walls ||
                        !metaQuery.TryGetComponent(uid, out var meta) || meta.EntityPrototype is not { } prototype ||
                        GetWallArt(prototype) is not { } wall)
                        continue;

                    // The prototype icon represents architecture only: no live sprite layers, occupants,
                    // blood overlays, selection outlines, cloaked entities or attached gear are sampled.
                    var quad = new Box2Rotated(cell, xform.LocalRotation, cell.Center);
                    handle.DrawTextureRect(wall, quad, TerrainInShadow);
                    break;
                }
            }
        }
        finally
        {
            handle.UseShader(null);
            handle.SetTransform(Matrix3x2.Identity);
        }
    }

    private TileArt GetTileArt(int id)
    {
        if (_tileArt.TryGetValue(id, out var art))
            return art;
        if (_tileTypes.TryGetDefinition(id, out var def) && def.Sprite is { } path &&
            _resources.TryGetResource<TextureResource>(path, out var resource))
            art = new(resource.Texture, def.AllowRotationMirror);
        _tileArt.Add(id, art);
        return art;
    }

    private Texture? GetWallArt(EntityPrototype prototype)
    {
        if (!_wallArt.TryGetValue(prototype, out var art))
        {
            art = prototype.TryGetComponent(out IconComponent? icon, _components) ? _sprites.GetIcon(icon) : null;
            _wallArt.Add(prototype, art);
        }
        return art;
    }

    private static Matrix3x2 OrientationAt(int orientation, Vector2 center)
    {
        var mirror = orientation < 4 ? Vector2.One :
            (orientation & 1) == 0 ? new Vector2(-1, 1) : new Vector2(1, -1);
        return Matrix3x2.CreateScale(mirror, center) *
            Matrix3x2.CreateRotation((orientation & 3) * (MathF.PI / 2f), center);
    }

    public void InvalidateArt()
    {
        _tileArt.Clear();
        _wallArt.Clear();
    }

    protected override void DisposeBehavior()
    {
        _hidden.Dispose();
        InvalidateArt();
        base.DisposeBehavior();
    }
}
