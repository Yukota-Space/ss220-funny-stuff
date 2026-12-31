// c SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Shared.SS220.Lighting;
using Robust.Client.ComponentTrees;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.Enums;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client.SS220.Lighting;

internal sealed class StationPropNormalOverlay : Overlay
{
    [Dependency] private readonly IEntityManager _entities = default!;
    [Dependency] private readonly ILightManager _lights = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;
    [Dependency] private readonly IResourceCache _resources = default!;

    private const int Side = 16;
    private const int Slots = Side * Side;
    private const int CellPixels = 32;
    private const int MaxViewTiles = 4096;
    private static readonly ProtoId<ShaderPrototype> ShaderId = "SS220SpriteNormalMap";
    private readonly SpriteTreeSystem _tree;
    private readonly Dictionary<ResPath, Dictionary<string, (Page Page, int Index)>> _catalog = new();
    private readonly List<Page> _pages = new();
    private readonly List<Entity<SpriteComponent, TransformComponent>> _visible = new();
    private readonly List<(SpriteComponent.Layer Layer, ShaderInstance Shader)> _applied = new();
    private bool _loaded;

    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowEntities | OverlaySpace.WorldSpace;

    public StationPropNormalOverlay()
    {
        IoCManager.InjectDependencies(this);
        _tree = _entities.System<SpriteTreeSystem>();
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        RestoreLayers();
        if (args.Space != OverlaySpace.WorldSpaceBelowEntities || !_lights.Enabled || !_lights.DrawLighting ||
            args.Viewport.Eye is not { DrawLight: true } || args.WorldAABB.Width * args.WorldAABB.Height > MaxViewTiles ||
            !_entities.TryGetComponent<MapComponent>(args.MapUid, out var map) || !map.LightingEnabled)
            return;

        if (!_loaded)
            LoadCatalog();

        _visible.Clear();
        _tree.QueryAabb(_visible, args.MapId, args.WorldAABB);
        foreach (var ent in _visible)
        {
            var sprite = ent.Comp1;
            if (!sprite.Visible || sprite.PostShader != null || sprite.AllLayers is not IReadOnlyList<SpriteComponent.Layer> layers)
                continue;

            // A shader-copy layer owns its target's shader. Don't interfere with either end.
            var hasShaderInput = false;
            for (var i = 0; i < layers.Count; i++)
            {
                if (layers[i].CopyToShaderParameters == null)
                    continue;
                hasShaderInput = true;
                break;
            }
            if (hasShaderInput)
                continue;

            for (var i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (!layer.Visible || layer.Shader != null || layer.ShaderPrototype != null ||
                    layer.State.Name is not { } name || layer.ActualState == null || layer.ActualRsi is not { } rsi ||
                    !_catalog.TryGetValue(rsi.Path, out var states) || !states.TryGetValue(name, out var cell))
                    continue;
                if (GetMaterial(cell.Page, cell.Index) is not { } material)
                    continue;

                layer.Shader = material;
                _applied.Add((layer, material));
            }
        }
        _visible.Clear();
    }

    private void LoadCatalog()
    {
        foreach (var atlas in _prototypes.EnumeratePrototypes<SpriteNormalAtlasPrototype>())
        {
            var page = new Page(atlas.Texture);
            _pages.Add(page);
            foreach (var (path, states) in atlas.States)
            {
                var key = new ResPath(path);
                if (!_catalog.TryGetValue(key, out var entries))
                    _catalog.Add(key, entries = new Dictionary<string, (Page, int)>(StringComparer.Ordinal));
                foreach (var (state, slot) in states)
                {
                    if ((uint) slot < Slots)
                        entries.TryAdd(state, (page, slot));
                }
            }
        }
        _loaded = true;
    }

    private ShaderInstance? GetMaterial(Page page, int slot)
    {
        if (!page.LoadAttempted)
        {
            page.LoadAttempted = true;
            if (_resources.TryGetResource<TextureResource>(page.Path, out var value) &&
                value.Texture.Width == Side * CellPixels && value.Texture.Height == Side * CellPixels)
                page.Resource = value;
        }
        if (page.Resource == null || page.Materials[slot] != null)
            return page.Materials[slot];

        var x = slot % Side;
        var y = Side - 1 - slot / Side;
        var shader = _prototypes.Index(ShaderId).InstanceUnique();
        shader.SetParameter("NormalSheet", page.Resource.Texture);
        shader.SetParameter("NormalRect", new Vector4(x, y, x + 1, y + 1) / Side);
        shader.SetParameter("NormalSrgb", false);
        shader.MakeImmutable();
        return page.Materials[slot] = shader;
    }

    private void RestoreLayers()
    {
        foreach (var (layer, material) in _applied)
        {
            if (ReferenceEquals(layer.Shader, material))
                layer.Shader = null;
        }
        _applied.Clear();
    }

    public void Invalidate()
    {
        RestoreLayers();
        foreach (var page in _pages)
        {
            foreach (var material in page.Materials)
                material?.Dispose();
        }
        _pages.Clear();
        _catalog.Clear();
        _loaded = false;
    }

    protected override void DisposeBehavior()
    {
        Invalidate();
        base.DisposeBehavior();
    }

    private sealed class Page(ResPath path)
    {
        public readonly ResPath Path = path;
        public readonly ShaderInstance?[] Materials = new ShaderInstance?[Slots];
        public TextureResource? Resource;
        public bool LoadAttempted;
    }
}
