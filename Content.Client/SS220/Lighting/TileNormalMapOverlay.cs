// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Shared.SS220.Lighting;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client.SS220.Lighting;

public sealed class TileNormalMapOverlay : GridOverlay
{
    [Dependency] private readonly IEntityManager _entities = default!;
    [Dependency] private readonly ILogManager _logs = default!;
    [Dependency] private readonly ILightManager _lights = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;
    [Dependency] private readonly IResourceCache _resources = default!;
    [Dependency] private readonly ITileDefinitionManager _tiles = default!;

    private static readonly ProtoId<ShaderPrototype> ShaderId = "SS220TileNormalMap";
    private const float GradientRadius = 0.65f;
    private const int BatchQuads = 256;
    private static readonly ushort[] Indices = MakeIndices();
    private static readonly TileFrame[] Frames = MakeFrames();
    private readonly Dictionary<int, (Material Material, bool Rotates)> _byTile = new();
    private readonly Dictionary<ResPath, Material> _byTexture = new();
    private readonly ISawmill _log;
    private readonly SharedMapSystem _map;
    private readonly SharedTransformSystem _transform;
    private ShaderInstance? _shader;

    public TileNormalMapOverlay()
    {
        IoCManager.InjectDependencies(this);
        _log = _logs.GetSawmill("lighting.normal_maps");
        _map = _entities.System<SharedMapSystem>();
        _transform = _entities.System<SharedTransformSystem>();
        ZIndex = -100;
    }

    public void Invalidate()
    {
        _byTile.Clear();
        _byTexture.Clear();
        _shader?.Dispose();
        _shader = null;
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        return _lights.Enabled && _lights.DrawLighting && args.Viewport.Eye is { DrawLight: true }
            && args.Viewport.Size.X > 0 && args.Viewport.Size.Y > 0
            && _entities.TryGetComponent<MapComponent>(args.MapUid, out var map) && map.LightingEnabled;
    }

    private void LoadMaterials()
    {
        _shader = _prototypes.Index(ShaderId).InstanceUnique();
        foreach (var binding in _prototypes.EnumeratePrototypes<TileNormalMapPrototype>())
        {
            if (!_tiles.TryGetDefinition(binding.ID, out var tile) || tile.Sprite == null)
            {
                _log.Warning($"No drawable tile matches '{binding.ID}'.");
                continue;
            }

            if (!_byTexture.TryGetValue(binding.Normal, out var material))
            {
                material = new Material(binding.Normal, tile.Variants, _log);
                _byTexture.Add(binding.Normal, material);
            }

            if (material.Variants != tile.Variants)
            {
                _log.Warning($"Variant count mismatch for '{binding.ID}' and {binding.Normal}.");
                continue;
            }

            _byTile[tile.TileId] = (material, tile.AllowRotationMirror);
        }
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var viewport = args.Viewport;
        var gridMatrix = _transform.GetWorldMatrix(Grid.Owner);
        var screenMatrix = gridMatrix * viewport.GetWorldToLocalMatrix();
        var axisX = Vector2.TransformNormal(Vector2.UnitX, screenMatrix);
        var axisY = Vector2.TransformNormal(Vector2.UnitY, screenMatrix);
        var pixels = MathF.Min(axisX.Length(), axisY.Length());
        if (pixels <= 6f)
            return;

        if (_shader == null)
            LoadMaterials();

        if (_byTile.Count == 0)
            return;

        var localView = _transform.GetInvWorldMatrix(Grid.Owner).TransformBox(args.WorldBounds);
        var gridBounds = Grid.Comp.LocalAABB;
        var bottom = Vector2.Max(localView.BottomLeft, gridBounds.BottomLeft);
        var top = Vector2.Min(localView.TopRight, gridBounds.TopRight);
        if (top.X <= bottom.X || top.Y <= bottom.Y)
            return;

        var texelScale = new Vector2(1f / viewport.Size.X, -1f / viewport.Size.Y);
        var shader = _shader!;
        shader.SetParameter("LightField", viewport.LightRenderTarget.Texture);
        shader.SetParameter("StepX", axisX * texelScale * GradientRadius);
        shader.SetParameter("StepY", axisY * texelScale * GradientRadius);
        shader.SetParameter("Detail", Math.Clamp((pixels - 6f) / 10f, 0f, 1f));

        var handle = args.WorldHandle;
        var drawing = false;
        var tiles = _map.GetLocalTilesEnumerator(Grid.Owner, Grid.Comp, new Box2(bottom, top));
        while (tiles.MoveNext(out var entry))
        {
            var tile = entry.Tile;
            if (!_byTile.TryGetValue(tile.TypeId, out var binding))
                continue;

            var material = binding.Material;
            if (tile.Variant >= material.Variants || !material.EnsureLoaded(_resources))
                continue;

            if (!drawing)
            {
                drawing = true;
                RequiresFlush = true;
                handle.SetTransform(gridMatrix);
                handle.UseShader(shader);
            }

            var orientation = binding.Rotates ? tile.RotationMirroring & 7 : 0;
            material.Add(entry.GridIndices, tile.Variant, Frames[orientation]);
            if (material.Count == BatchQuads)
                material.Flush(handle);
        }

        if (!drawing)
            return;

        foreach (var material in _byTexture.Values)
        {
            if (material.Count != 0)
                material.Flush(handle);
        }
        handle.UseShader(null);
        handle.SetTransform(Matrix3x2.Identity);
    }

    protected override void DisposeBehavior()
    {
        Invalidate();
        base.DisposeBehavior();
    }

    private sealed class Material(ResPath path, int variants, ISawmill log)
    {
        public readonly int Variants = variants;
        public int Count { get; private set; }
        private TextureResource? _resource;
        private DrawVertexUV2DColor[]? _vertices;
        private bool _tried;

        public bool EnsureLoaded(IResourceCache resources)
        {
            if (!_tried)
            {
                _tried = true;
                if (resources.TryGetResource<TextureResource>(path, out var resource) &&
                    resource.Texture.Width == EyeManager.PixelsPerMeter * Variants &&
                    resource.Texture.Height == EyeManager.PixelsPerMeter)
                {
                    _resource = resource;
                    _vertices = new DrawVertexUV2DColor[BatchQuads * 4];
                }
                else
                {
                    log.Warning($"Skipping {path}: expected a {EyeManager.PixelsPerMeter * Variants} by {EyeManager.PixelsPerMeter} normal strip.");
                }
            }

            return _resource != null;
        }

        public void Add(Vector2 position, byte variant, in TileFrame frame)
        {
            var offset = Count * 4;
            var vertices = _vertices!;
            vertices[offset] = MakeVertex(position, frame.BottomLeft, frame.Axes, variant);
            vertices[offset + 1] = MakeVertex(position + Vector2.UnitX, frame.BottomRight, frame.Axes, variant);
            vertices[offset + 2] = MakeVertex(position + Vector2.One, frame.TopRight, frame.Axes, variant);
            vertices[offset + 3] = MakeVertex(position + Vector2.UnitY, frame.TopLeft, frame.Axes, variant);
            Count++;
        }

        private DrawVertexUV2DColor MakeVertex(Vector2 position, Vector2 uv, Vector2 axes, byte variant)
        {
            return new DrawVertexUV2DColor(position, new Vector2((variant + uv.X) / Variants, uv.Y), Color.White)
            {
                UV2 = axes,
            };
        }

        public void Flush(DrawingHandleWorld handle)
        {
            handle.DrawPrimitives(DrawPrimitiveTopology.TriangleList, _resource!.Texture,
                Indices.AsSpan(0, Count * 6), _vertices.AsSpan(0, Count * 4));
            Count = 0;
        }
    }

    private readonly record struct TileFrame(Vector2 BottomLeft, Vector2 BottomRight, Vector2 TopRight,
        Vector2 TopLeft, Vector2 Axes);

    private static TileFrame[] MakeFrames()
    {
        Vector2[] corners = [Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY];
        var frames = new TileFrame[8];
        var rotated = new Vector2[4];
        for (var orientation = 0; orientation < frames.Length; orientation++)
        {
            for (var corner = 0; corner < 4; corner++)
            {
                var uv = corners[(corner - (orientation & 3) + 4) & 3];
                if (orientation >= 4 && (orientation & 1) == 0)
                    uv.X = 1f - uv.X;
                else if (orientation >= 4)
                    uv.Y = 1f - uv.Y;
                rotated[corner] = uv;
            }

            var x = rotated[1] - rotated[0];
            var y = rotated[3] - rotated[0];
            var axes = new Vector2(x.X + 2f * x.Y, y.X + 2f * y.Y);
            frames[orientation] = new TileFrame(rotated[0], rotated[1], rotated[2], rotated[3], axes);
        }
        return frames;
    }

    private static ushort[] MakeIndices()
    {
        var indices = new ushort[BatchQuads * 6];
        for (var i = 0; i < BatchQuads; i++)
        {
            var vertex = i * 4;
            var offset = i * 6;
            indices[offset] = (ushort)vertex;
            indices[offset + 1] = (ushort)(vertex + 1);
            indices[offset + 2] = (ushort)(vertex + 2);
            indices[offset + 3] = (ushort)vertex;
            indices[offset + 4] = (ushort)(vertex + 2);
            indices[offset + 5] = (ushort)(vertex + 3);
        }
        return indices;
    }
}
