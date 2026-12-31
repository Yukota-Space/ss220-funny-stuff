// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Client.Body;
using Content.Client.Inventory;
using Content.Shared.Clothing;
using Content.Shared.Clothing.Components;
using Content.Shared.Humanoid;
using Content.Shared.Inventory;
using Content.Shared.SS220.Blood;
using Content.Shared.SS220.CCVars;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Configuration;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;

namespace Content.Client.SS220.Blood;

public sealed class BloodStainVisualsSystem : EntitySystem
{
    [Dependency] private readonly IConfigurationManager _config = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;
    [Dependency] private readonly SpriteSystem _sprites = default!;
    [Dependency] private readonly InventorySystem _inventory = default!;
    [Dependency] private readonly SharedContainerSystem _containers = default!;

    private static readonly ProtoId<ShaderPrototype> StainShader = "BloodStain";
    private static readonly HumanoidVisualLayers[] SkinLayers =
    [
        HumanoidVisualLayers.Head, HumanoidVisualLayers.Chest,
        HumanoidVisualLayers.LArm, HumanoidVisualLayers.RArm,
        HumanoidVisualLayers.LHand, HumanoidVisualLayers.RHand,
        HumanoidVisualLayers.LLeg, HumanoidVisualLayers.RLeg,
        HumanoidVisualLayers.LFoot, HumanoidVisualLayers.RFoot,
        HumanoidVisualLayers.Snout, HumanoidVisualLayers.SnoutCover,
        HumanoidVisualLayers.HeadSide, HumanoidVisualLayers.HeadTop,
        HumanoidVisualLayers.Tail
    ];

    private bool _enabled;
    private readonly Dictionary<EntityUid, StainVisuals> _instances = new();
    private readonly HashSet<EntityUid> _pending = new();

    private readonly record struct LayerStain(SpriteComponent.Layer Layer, ShaderInstance Applied, ShaderInstance? Original);

    private sealed class StainVisuals(ShaderInstance shader)
    {
        public readonly ShaderInstance Shader = shader;
        public ShaderInstance? DisplacedShader;
        public readonly List<LayerStain> WorldLayers = new();
        public readonly List<LayerStain> WornLayers = new();
    }

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<BloodStainComponent, ComponentStartup>(OnStartup);
        SubscribeLocalEvent<BloodStainComponent, AfterAutoHandleStateEvent>(OnState);
        SubscribeLocalEvent<BloodStainComponent, EquipmentVisualsUpdatedEvent>(OnWornLayers);
        SubscribeLocalEvent<BloodStainComponent, ClothingGotUnequippedEvent>(OnUnequipped);
        SubscribeLocalEvent<BloodStainComponent, ComponentShutdown>(OnRemoved);
        SubscribeLocalEvent<BloodStainComponent, BodyVisualChangedEvent>(OnBodyVisualChanged);
        Subs.CVar(_config, CCVars220.BloodVisuals, SetEnabled, true);
    }

    public override void Shutdown()
    {
        ClearVisuals();
        base.Shutdown();
    }

    private void SetEnabled(bool enabled)
    {
        if (_enabled == enabled)
            return;

        _enabled = enabled;
        if (!enabled)
        {
            ClearVisuals();
            return;
        }

        var stains = AllEntityQuery<BloodStainComponent>();
        while (stains.MoveNext(out var uid, out var stain))
        {
            if (stain.Coverage > 0f)
                _pending.Add(uid);
        }
    }

    private void ClearVisuals()
    {
        foreach (var visuals in _instances.Values)
            RemoveVisuals(visuals);

        _instances.Clear();
        _pending.Clear();
    }

    private void OnStartup(Entity<BloodStainComponent> item, ref ComponentStartup args)
    {
        if (_enabled)
            _pending.Add(item);
    }

    private void OnState(Entity<BloodStainComponent> item, ref AfterAutoHandleStateEvent args)
    {
        if (_enabled)
            _pending.Add(item);
    }

    private void OnBodyVisualChanged(EntityUid uid, BloodStainComponent stain, BodyVisualChangedEvent args)
    {
        if (_enabled && stain.Coverage > 0f)
            _pending.Add(uid);
    }

    private void OnWornLayers(EntityUid item, BloodStainComponent component, EquipmentVisualsUpdatedEvent args)
    {
        if (!_enabled || component.Coverage <= 0f || !TryComp(args.Equipee, out SpriteComponent? sprite))
            return;

        var visuals = GetVisuals((item, component));
        RemoveFrom(visuals.WornLayers);
        foreach (var key in args.RevealedLayers)
        {
            if (_sprites.TryGetLayer((args.Equipee, sprite), key, out var layer, logMissing: false))
                ApplyTo(layer, visuals, visuals.WornLayers);
        }

        if (visuals.DisplacedShader != null)
            SetStainParameters(visuals.DisplacedShader, component);
    }

    private void OnUnequipped(Entity<BloodStainComponent> item, ref ClothingGotUnequippedEvent args)
    {
        if (_instances.TryGetValue(item, out var visuals))
            RemoveFrom(visuals.WornLayers);
    }

    private void OnRemoved(Entity<BloodStainComponent> item, ref ComponentShutdown args)
    {
        _pending.Remove(item);
        if (_instances.Remove(item, out var visuals))
            RemoveVisuals(visuals);
    }

    public override void FrameUpdate(float frameTime)
    {
        if (!_enabled)
            return;

        foreach (var uid in _pending)
        {
            if (!TryComp(uid, out BloodStainComponent? stain) || stain.Coverage <= 0f)
            {
                if (_instances.Remove(uid, out var removed))
                    RemoveVisuals(removed);

                continue;
            }

            var visuals = GetVisuals((uid, stain));
            if (TryComp(uid, out SpriteComponent? dropped))
            {
                RemoveFrom(visuals.WorldLayers);
                if (HasComp<HumanoidProfileComponent>(uid))
                {
                    foreach (var key in SkinLayers)
                    {
                        if (_sprites.TryGetLayer((uid, dropped), key, out var layer, logMissing: false))
                            ApplyTo(layer, visuals, visuals.WorldLayers);
                    }
                }
                else
                {
                    foreach (var layer in dropped.AllLayers)
                    {
                        if (layer is SpriteComponent.Layer spriteLayer)
                            ApplyTo(spriteLayer, visuals, visuals.WorldLayers);
                    }
                }
            }

            if (!TryComp(uid, out ClothingComponent? clothing) || clothing.InSlot is not { } slot ||
                !_containers.TryGetContainingContainer(uid, out var container) ||
                !_inventory.TryGetSlotEntity(container.Owner, slot, out var equipped) || equipped != uid ||
                !TryComp(container.Owner, out InventorySlotsComponent? slots) ||
                !slots.VisualLayerKeys.TryGetValue(slot, out var keys))
                continue;

            OnWornLayers(uid, stain, new EquipmentVisualsUpdatedEvent(container.Owner, slot, keys));
        }

        _pending.Clear();
    }

    private StainVisuals GetVisuals(Entity<BloodStainComponent> item)
    {
        if (!_instances.TryGetValue(item, out var visuals))
        {
            visuals = new StainVisuals(_prototypes.Index(StainShader).InstanceUnique());
            _instances.Add(item, visuals);
        }

        SetStainParameters(visuals.Shader, item.Comp);
        if (visuals.DisplacedShader != null)
            SetStainParameters(visuals.DisplacedShader, item.Comp);

        return visuals;
    }

    private void ApplyTo(SpriteComponent.Layer layer, StainVisuals visuals, List<LayerStain> layers)
    {
        if (layer.CopyToShaderParameters != null || layer.ShaderPrototype == SpriteSystem.UnshadedId)
            return;

        var shader = visuals.Shader;
        if (layer.ShaderPrototype?.Id is "DisplacedDraw" or "DisplacedStencilDraw")
        {
            if (visuals.DisplacedShader == null)
            {
                visuals.DisplacedShader = _prototypes.Index(StainShader).InstanceUnique();
                visuals.DisplacedShader.SetParameter("DisplacementSize", 127f);
            }

            shader = visuals.DisplacedShader;
        }
        else if (layer.Shader != null)
        {
            return;
        }

        layers.Add(new LayerStain(layer, shader, layer.Shader));
        layer.Shader = shader;
    }

    private static void SetStainParameters(ShaderInstance shader, BloodStainComponent stain)
    {
        shader.SetParameter("StainColor", stain.Color);
        shader.SetParameter("Coverage", stain.Coverage);
        shader.SetParameter("Dryness", stain.Dried ? 1f : 0f);
    }

    private static void RemoveFrom(List<LayerStain> layers)
    {
        foreach (var (layer, applied, original) in layers)
        {
            if (layer.Shader == applied)
                layer.Shader = original;
        }

        layers.Clear();
    }

    private static void RemoveVisuals(StainVisuals visuals)
    {
        RemoveFrom(visuals.WorldLayers);
        RemoveFrom(visuals.WornLayers);
        visuals.Shader.Dispose();
        visuals.DisplacedShader?.Dispose();
    }
}

