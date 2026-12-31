// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Client.Atmos.Overlays;
using Content.Client.SS220.NightVision;
using Content.Client.SS220.Overlays;
using Content.Client.Viewport;
using Content.Shared.Bed.Sleep;
using Content.Shared.Eye.Blinding.Components;
using Content.Shared.Flash.Components;
using Content.Shared.Ghost;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Salvage;
using Content.Shared.StatusEffectNew;
using Content.Shared.Weather;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Containers;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Client.SS220.Visibility;

public readonly record struct SS220VisibilityScope(EntityUid Observer);

public sealed class SS220VisibilityObserverSystem : EntitySystem
{
    [Dependency] private readonly SharedContainerSystem _containers = default!;
    [Dependency] private readonly IEyeManager _eyes = default!;
    [Dependency] private readonly ILightManager _lights = default!;
    [Dependency] private readonly IPlayerManager _players = default!;
    [Dependency] private readonly IOverlayManager _overlays = default!;
    [Dependency] private readonly StatusEffectsSystem _statuses = default!;
    [Dependency] private readonly NightVisionSystem _nightVision = default!;

    public bool IsPrimaryViewport(IClydeViewport viewport) =>
        _eyes.MainViewport is ScalingViewport main && main.OwnsRenderViewport(viewport);

    public bool TryGetScope(IClydeViewport viewport, out SS220VisibilityScope scope)
    {
        scope = default;
        if (!IsPrimaryViewport(viewport) || !_lights.Enabled || !_lights.DrawLighting || !_lights.DrawHardFov ||
            viewport.Eye is not { DrawFov: true, DrawLight: true } eye || !ReferenceEquals(eye, _eyes.CurrentEye) ||
            _players.LocalEntity is not { } viewer || !TryComp<EyeComponent>(viewer, out var ownerEye) ||
            !ReferenceEquals(ownerEye.Eye, eye) || ownerEye.Target is { } target && target != viewer ||
            ownerEye.VisibilityMask != EyeComponent.DefaultVisibilityMask)
            return false;

        if (!TryComp(viewer, out TransformComponent? xform) || xform.MapID == MapId.Nullspace ||
            xform.MapID != eye.Position.MapId || xform.MapUid is not { } map ||
            !TryComp<MapComponent>(map, out var mapComponent) || !mapComponent.LightingEnabled ||
            !TryComp<MobStateComponent>(viewer, out var mob) || mob.CurrentState != MobState.Alive ||
            HasComp<GhostComponent>(viewer) || _containers.IsEntityOrParentInContainer(viewer, xform: xform) ||
            HasComp<RestrictedRangeComponent>(map) || _statuses.HasEffectComp<WeatherStatusEffectComponent>(map))
            return false;

        if (TryComp<BlindableComponent>(viewer, out var blind) && (blind.IsBlind || blind.GraceFrame || blind.LightSetup) ||
            TryComp<EyeClosingComponent>(viewer, out var eyelids) && eyelids.EyesClosed ||
            HasComp<FlashedComponent>(viewer) || HasComp<TemporaryBlindnessComponent>(viewer) ||
            HasComp<SleepingComponent>(viewer) || TryComp<BlurryVisionComponent>(viewer, out var blur) && blur.Magnitude > 0 ||
            _overlays.HasOverlay<ThermalVisionOverlay>() || _overlays.HasOverlay<KeenHearingOverlay>() ||
            _overlays.HasOverlay<GasTileDangerousTemperatureOverlay>() || _nightVision.GetProfile(viewport) != null)
            return false;

        scope = new(viewer);
        return true;
    }
}
