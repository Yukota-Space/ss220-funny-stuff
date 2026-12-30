// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Server.Light.EntitySystems;
using Content.Shared.Item.ItemToggle.Components;
using Content.Shared.Light.Components;
using Content.Shared.Light.EntitySystems;
using Robust.Server.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private HandheldLightSystem _raidHandheldLights = default!;
    [Dependency] private UnpoweredFlashlightSystem _raidUnpoweredLights = default!;

    private static readonly string[] RaidLightSlots = ["head", "outerClothing", "mask"];
    private const float RaidLightSampleRadius = 12f;
    private const float RaidDarkThreshold = .12f;
    private const float RaidBrightThreshold = .25f;
    private readonly HashSet<Entity<PointLightComponent>> _raidLightSamples = new();

    private void UpdateRaidLighting(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TimeSpan now)
    {
        if (now < npc.Comp.NextRaidLightCheck || !CanStartAction(npc))
            return;

        npc.Comp.NextRaidLightCheck = now + TimeSpan.FromSeconds(2.4);
        var ambient = EstimateRaidAmbientLight(npc);
        npc.Comp.RaidAmbientLight = ambient;
        if (ambient < RaidDarkThreshold)
            npc.Comp.RaidDarkSamples = Math.Clamp(npc.Comp.RaidDarkSamples + 1, 0, 2);
        else if (ambient > RaidBrightThreshold)
            npc.Comp.RaidDarkSamples = Math.Clamp(npc.Comp.RaidDarkSamples - 1, -2, 0);
        else
            npc.Comp.RaidDarkSamples = 0;

        if (npc.Comp.RaidDarkSamples >= 2)
            npc.Comp.RaidDarkArea = true;
        else if (npc.Comp.RaidDarkSamples <= -2)
            npc.Comp.RaidDarkArea = false;

        var allowDraw = npc.Comp.RaidDarkArea && raid.Phase == RaidPhase.Active && !npc.Comp.PerformingEva
            && npc.Comp.Hostile == null && npc.Comp.Intent is (RaidIntent.Hold or RaidIntent.Move)
            && now >= npc.Comp.NextRaidLightToggle;
        var item = FindRaidLight(npc, allowDraw);
        if (npc.Comp.RaidLightItem is { } previous && previous != item
            && !TerminatingOrDeleted(previous) && IsPersonalItem(npc, previous))
            TrySetRaidLight(npc, previous, false);
        npc.Comp.RaidLightItem = item;

        if (item is not { } light || now < npc.Comp.NextRaidLightToggle)
            return;

        if (IsRaidLightActive(light) == npc.Comp.RaidDarkArea)
        {
            if (!npc.Comp.RaidDarkArea && _hands.IsHolding(npc.Owner, light))
                TryStow(npc, light);
            return;
        }

        var changed = TrySetRaidLight(npc, light, npc.Comp.RaidDarkArea);
        npc.Comp.NextRaidLightToggle = now + TimeSpan.FromSeconds(changed ? 8 : 20);
        if (changed && !npc.Comp.RaidDarkArea && _hands.IsHolding(npc.Owner, light))
            TryStow(npc, light);
    }

    private float EstimateRaidAmbientLight(EntityUid npc)
    {
        var xform = Transform(npc);
        var lightLevel = xform.MapUid is { } map && TryComp(map, out MapLightComponent? mapLight)
            ? RaidLightLuminance(mapLight.AmbientLightColor) : 0f;
        if (lightLevel >= RaidBrightThreshold)
            return lightLevel;

        _raidLightSamples.Clear();
        _lookup.GetEntitiesInRange<PointLightComponent>(xform.Coordinates, RaidLightSampleRadius, _raidLightSamples, LookupFlags.Uncontained);
        foreach (var source in _raidLightSamples)
        {
            var light = source.Comp;
            if (!light.Enabled || light.ContainerOccluded || light.MaskAutoRotate || light.Radius <= 0f
                || _containers.IsEntityInContainer(source.Owner)
                || !xform.Coordinates.TryDistance(EntityManager, Transform(source).Coordinates, out var distance)
                || distance >= light.Radius)
                continue;

            var radial = 1f - distance / light.Radius;
            var contribution = Math.Max(0f, light.Energy) * RaidLightLuminance(light.Color) * radial * radial;
            if (contribution < .015f || !CanSee(npc, source.Owner, light.Radius + .05f))
                continue;

            lightLevel += contribution;
            if (lightLevel >= RaidBrightThreshold)
                break;
        }

        _raidLightSamples.Clear();
        return Math.Clamp(lightLevel, 0f, 1f);
    }

    private static float RaidLightLuminance(Color color)
    {
        return Math.Clamp(.2126f * color.R + .7152f * color.G + .0722f * color.B, 0f, 1f);
    }

    private EntityUid? FindRaidLight(Entity<AutonomousRaiderComponent> npc, bool allowDraw)
    {
        foreach (var slot in RaidLightSlots)
        {
            if (_inventory.TryGetSlotEntity(npc, slot, out var equipped) && IsSupportedRaidLight(equipped.Value))
                return equipped;
        }

        foreach (var held in _hands.EnumerateHeld(npc.Owner))
        {
            if (IsSupportedRaidLight(held))
                return held;
        }

        if (!allowDraw || !_hands.TryGetEmptyHand(npc.Owner, out _))
            return null;

        foreach (var item in npc.Comp.Inventory)
        {
            if (!IsSupportedRaidLight(item) || !IsPersonalItem(npc, item) || !TryPrepareHand(npc, item))
                continue;

            if (_hands.IsHolding(npc.Owner, item))
                return item;
        }

        return null;
    }

    private bool IsSupportedRaidLight(EntityUid item)
    {
        return !TerminatingOrDeleted(item) && HasComp<PointLightComponent>(item)
            && (HasComp<HandheldLightComponent>(item) || HasComp<UnpoweredFlashlightComponent>(item)
                || HasComp<ItemTogglePointLightComponent>(item) && HasComp<ItemToggleComponent>(item));
    }

    private bool IsRaidLightActive(EntityUid item)
    {
        if (TryComp(item, out HandheldLightComponent? handheld))
            return handheld.Activated;
        if (TryComp(item, out UnpoweredFlashlightComponent? unpowered))
            return unpowered.LightOn;
        return TryComp(item, out ItemToggleComponent? toggle) && toggle.Activated;
    }

    private bool TrySetRaidLight(EntityUid user, EntityUid item, bool enabled)
    {
        if (IsRaidLightActive(item) == enabled)
            return true;
        if (TryComp(item, out HandheldLightComponent? handheld))
            return enabled ? _raidHandheldLights.TurnOn(user, (item, handheld)) : _raidHandheldLights.TurnOff((item, handheld));
        if (TryComp(item, out UnpoweredFlashlightComponent? unpowered))
            _raidUnpoweredLights.SetLight((item, unpowered), enabled, user);
        else if (HasComp<ItemTogglePointLightComponent>(item))
            _raidToggles.TrySetActive(item, enabled, user, predicted: false, showPopup: false);
        return IsRaidLightActive(item) == enabled;
    }
}
