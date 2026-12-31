// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Server.Atmos.Components;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Body.Components;
using Content.Server.Hands.Systems;
using Content.Server.NPC.Components;
using Content.Shared.Actions;
using Content.Shared.Actions.Components;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Content.Shared.Atmos.EntitySystems;
using Content.Shared.Body.Components;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Clothing.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Systems;
using Robust.Shared.Random;
using Content.Shared.Doors.Components;
using Content.Shared.Doors.Systems;
using Content.Shared.Emag.Components;
using Content.Shared.Inventory;
using Content.Shared.Item;
using Content.Shared.Lock;
using Content.Shared.Medical;
using Content.Shared.Medical.Healing;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Content.Server.Shuttles.Components;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.Storage;
using Content.Shared.Storage.Components;
using Content.Shared.Storage.EntitySystems;
using Content.Shared.Temperature.Components;
using Content.Shared.Tools.Components;
using Content.Shared.Tools.Systems;
using Content.Shared.Trigger.Components;
using Content.Shared.Trigger.Components.Triggers;
using Content.Shared.Weapons.Melee;
using Content.Shared.Weapons.Ranged;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Prototypes;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private DamageableSystem _damageable = default!;
    [Dependency] private SharedToolSystem _tools = default!;
    [Dependency] private AtmosphereSystem _atmosphere = default!;
    [Dependency] private SharedGasTankSystem _tanks = default!;
    [Dependency] private SharedJetpackSystem _jetpacks = default!;
    [Dependency] private SharedActionsSystem _actions = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private HandsSystem _hands = default!;
    [Dependency] private Content.Shared.Item.ItemToggle.ItemToggleSystem _raidToggles = default!;
    [Dependency] private SharedStorageSystem _storage = default!;
    [Dependency] private SharedEntityStorageSystem _entityStorage = default!;
    [Dependency] private SharedDoorSystem _doors = default!;
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;
    [Dependency] private ItemSlotsSystem _slots = default!;

    private static readonly string[] StorageSlots = ["belt", "back"];
    private static readonly EntProtoId SupplyCrate = "AutonomousRaidSupplyCrate";
    private static readonly EntProtoId MedicalCrate = "AutonomousRaidMedicalCrate";
    private static readonly EntProtoId EngineeringCrate = "AutonomousRaidEngineeringCrate";

    private void LoadShuttleStores(AutonomousRaidComponent raid, List<EntityCoordinates> tiles)
    {
        if (tiles.Count < 4)
            return;

        var offset = tiles.Count - 1;
        Spawn(SupplyCrate, tiles[offset]);
        Spawn(MedicalCrate, tiles[offset - 1]);
        Spawn(EngineeringCrate, tiles[offset - 2]);
        raid.SupplyPosition = tiles[offset - 1];
    }

    private void PrepareSuit(EntityUid uid)
    {
        if (!_inventory.TryGetSlotEntity(uid, "head", out _)
            && _inventory.TryGetSlotEntity(uid, "outerClothing", out var suit)
            && HasComp<ToggleableClothingComponent>(suit))
        {
            foreach (var action in _actions.GetActions(uid))
            {
                if (_actions.GetEvent(action.Owner) is Content.Shared.Clothing.EntitySystems.ToggleClothingEvent && action.Comp.Container == suit)
                {
                    _actions.PerformAction(uid, action);
                    break;
                }
            }
        }

        if (Transform(uid).GridUid != null)
            SetRaidMagboots(uid, true);
        if (TryComp(uid, out AutonomousRaiderComponent? npc))
            ReadInventory((uid, npc));
    }

    private void SetRaidMagboots(EntityUid uid, bool enabled)
    {
        if (!_inventory.TryGetSlotEntity(uid, "shoes", out var boots)
            || !HasComp<Content.Shared.Clothing.MagbootsComponent>(boots))
            return;

        _raidToggles.TrySetActive(boots.Value, enabled, uid, predicted: false, showPopup: false);
    }

    private void ReadInventory(Entity<AutonomousRaiderComponent> npc)
    {
        npc.Comp.Inventory.Clear();
        foreach (var item in _inventory.GetHandOrInventoryEntities(npc.Owner))
            AddInventoryItem(npc.Comp.Inventory, item, 0);
    }

    private void AddInventoryItem(List<EntityUid> items, EntityUid item, int depth)
    {
        if (TerminatingOrDeleted(item) || items.Count >= 96)
            return;

        items.Add(item);
        if (depth >= 3 || !TryComp(item, out StorageComponent? storage))
            return;

        foreach (var nested in storage.Container.ContainedEntities)
            AddInventoryItem(items, nested, depth + 1);
    }

    private bool IsHazardousAir(EntityCoordinates coordinates)
    {
        var gridUid = _transform.GetGrid(coordinates);
        if (!TryComp(gridUid, out MapGridComponent? grid))
            return true;

        var mapUid = _transform.GetMap(coordinates);
        var tile = _map.TileIndicesFor(gridUid.Value, grid, coordinates);
        var mixture = _atmosphere.GetTileMixture((gridUid.Value, null, null),
            mapUid is { } map ? (map, null) : null, tile);
        return IsHazardousAir(mixture);
    }

    private static bool IsHazardousAir(GasMixture? mixture)
    {
        return mixture == null || mixture.Pressure < 48 || mixture.Pressure > 190
            || mixture.Temperature is < 238f or > 345f
            || mixture.GetMoles(Gas.Oxygen) * Atmospherics.R * mixture.Temperature / mixture.Volume < 13f;
    }

    private void CheckAtmosphere(Entity<AutonomousRaiderComponent> npc, TransformComponent xform)
    {
        if (xform.GridUid != null && !npc.Comp.PerformingEva)
            SetRaidMagboots(npc, true);
        var hazardous = IsHazardousAir(_atmosphere.GetTileMixture((npc.Owner, xform)));
        var riskyTemperature = TryComp(npc, out TemperatureComponent? temperature)
            && temperature.CurrentTemperature is < 261f or > 331f;
        var suffocating = TryComp(npc, out RespiratorComponent? respirator) && respirator.SuffocationCycles >= 2;
        if (hazardous || suffocating)
        {
            if (!_inventory.TryGetSlotEntity(npc, "head", out _) && CanStartAction(npc))
                PrepareSuit(npc);
            TryConnectAir(npc);
        }

        var lowTank = TryComp(npc, out InternalsComponent? internals)
            && TryComp(internals.GasTankEntity, out GasTankComponent? tank)
            && tank.Air.Pressure < tank.OutputPressure * 1.65f;
        if (!hazardous && !suffocating && !riskyTemperature && xform.GridUid != null)
            npc.Comp.LastSafePosition = xform.Coordinates;

        npc.Comp.NeedsAir = riskyTemperature || suffocating || hazardous && (!CanSpacewalk(npc) || lowTank);
        if (npc.Comp.NeedsAir && !npc.Comp.WasLowOnAir)
            QueueCue(npc.Comp, RaidCue.Breathing);
        npc.Comp.WasLowOnAir = npc.Comp.NeedsAir;
    }

    private bool TryConnectAir(Entity<AutonomousRaiderComponent> npc)
    {
        if (TryComp(npc, out InternalsComponent? internals)
            && TryComp(internals.GasTankEntity, out GasTankComponent? current)
            && current.Air.Pressure >= current.OutputPressure * 1.5f)
            return true;

        var pressure = 0f;
        Entity<GasTankComponent>? best = null;
        foreach (var item in npc.Comp.Inventory)
        {
            if (TryComp(item, out GasTankComponent? candidate) && candidate.Air.Pressure > pressure
                && candidate.Air.Pressure >= candidate.OutputPressure * 1.5f
                && candidate.Air.GetMoles(Gas.Oxygen) > 0
                && IsPersonalItem(npc, item))
            {
                pressure = candidate.Air.Pressure;
                best = (item, candidate);
            }
        }

        if (best is not { } tank)
            return false;

        if (!_tanks.CanConnectToInternals(tank) && (!CanStartAction(npc) || !TryPrepareHand(npc, tank)))
            return false;

        return _tanks.ConnectToInternals(tank, npc);
    }

    private bool CanSpacewalk(EntityUid uid)
    {
        return _inventory.TryGetSlotEntity(uid, "outerClothing", out var suit)
            && HasComp<PressureProtectionComponent>(suit)
            && _inventory.TryGetSlotEntity(uid, "head", out var helmet)
            && HasComp<PressureProtectionComponent>(helmet)
            && TryComp(uid, out InternalsComponent? internals)
            && TryComp(internals.GasTankEntity, out GasTankComponent? tank)
            && tank.Air.Pressure > tank.OutputPressure;
    }

    private bool TryEnableJetpack(Entity<AutonomousRaiderComponent> npc)
    {
        if (TryComp(npc, out JetpackUserComponent? active))
        {
            if (IsPersonalItem(npc, active.Jetpack) && TryComp(active.Jetpack, out GasTankComponent? fuel)
                && fuel.Air.TotalMoles >= .005f)
                return true;

            if (TryComp(active.Jetpack, out JetpackComponent? oldJetpack))
                _jetpacks.SetEnabled(active.Jetpack, oldJetpack, false, npc);
        }

        foreach (var item in npc.Comp.Inventory)
        {
            if (!IsPersonalItem(npc, item) || !TryComp(item, out JetpackComponent? jetpack)
                || !TryComp(item, out GasTankComponent? tank) || tank.Air.TotalMoles < .005f)
                continue;

            _jetpacks.SetEnabled(item, jetpack, true, npc);
            if (HasComp<JetpackUserComponent>(npc))
                return true;
        }

        return false;
    }

    private bool CanLoot(EntityUid item)
    {
        return HasComp<GunComponent>(item) || HasComp<BallisticAmmoProviderComponent>(item)
            || HasComp<HealingComponent>(item) || HasComp<InjectorComponent>(item)
            || HasComp<ToolComponent>(item) || HasComp<EmagComponent>(item)
            || HasComp<GasTankComponent>(item) || HasComp<TimerTriggerComponent>(item)
            || HasComp<EntityStorageComponent>(item) || CanLootClothing(item) || IsRaidCredential(item);
    }

    private void ScoreEquipment(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TimeSpan now,
        ref RaidOrder order)
    {
        if (order.Score > 65 || npc.Comp.Intent == RaidIntent.Rescue || !IsOperative(npc))
            return;

        var gun = FindGun(npc);
        var missingAmmo = gun == null || _guns.GetAmmoCount(gun.Value) == 0 && !HasCompatibleMagazine(npc, gun.Value);
        var missingTreatment = npc.Comp.NeedsTreatment && !TrySelectTreatment(npc, npc, out _);
        var need = missingAmmo || missingTreatment || npc.Comp.NeedsAir;
        if (need && !npc.Comp.NeedsResupply)
            QueueCue(npc.Comp, RaidCue.Supplies);
        npc.Comp.NeedsResupply = need;
        foreach (var (candidate, observation) in npc.Comp.Observations)
        {
            if (now - observation.SeenAt > MemoryDuration || TerminatingOrDeleted(candidate)
                || !CanSee(npc, candidate, SightRange) || candidate == npc.Comp.FailedTarget && now < npc.Comp.RetryTargetAfter)
                continue;

            if ((HasComp<GunComponent>(candidate) || HasComp<BallisticAmmoProviderComponent>(candidate))
                && IsRaidPeerArmament(npc, raid, candidate))
                continue;

            var source = CanLoot(candidate) && HasComp<EntityStorageComponent>(candidate);
            var usable = missingAmmo && (HasComp<GunComponent>(candidate) && _guns.GetAmmoCount(candidate) > 0
                || gun is { } weapon && IsMagazineFor(candidate, weapon));
            usable |= missingTreatment && TreatmentValue(npc, candidate) > 0;
            usable |= npc.Comp.NeedsAir && TryComp(candidate, out GasTankComponent? tank) && tank.Air.Pressure > tank.OutputPressure;

            if (usable || need && source)
                ConsiderSquadTask(npc, raid, now, ref order, new RaidOrder(RaidIntent.Loot, usable ? 67 : 49, observation.Position, candidate));
            else if (!npc.Comp.NeedsAir && FindClothingUpgrade(npc, candidate) != null)
                ConsiderSquadTask(npc, raid, now, ref order, new RaidOrder(RaidIntent.Loot, 35, observation.Position, candidate));
            else if (IsBetterGun(npc, candidate, gun))
                ConsiderSquadTask(npc, raid, now, ref order, new RaidOrder(RaidIntent.Loot, 36, observation.Position, candidate));
        }

        if (missingTreatment || missingAmmo)
        {
            foreach (var ally in raid.Members)
            {
                if (ally == npc.Owner || !TryComp(ally, out AutonomousRaiderComponent? donor)
                    || !IsOperative(ally) || !npc.Comp.Observations.TryGetValue(ally, out var seen)
                    || now - seen.SeenAt > TimeSpan.FromSeconds(4) || Trust(npc.Comp, ally) < .29f)
                    continue;

                var spare = FindSpare(npc, ally, donor, gun, missingTreatment);
                if (spare is { } item)
                    ConsiderSquadTask(npc, raid, now, ref order, new RaidOrder(RaidIntent.Loot, 65, seen.Position, ally, item));
            }
        }

        if (order.Score < 40 && Transform(npc).GridUid == raid.Shuttle && raid.SupplyPosition is { } supplies)
            Consider(ref order, new RaidOrder(RaidIntent.Move, 40, supplies));
    }

    private EntityUid? FindSpare(EntityUid receiver, EntityUid donorUid, AutonomousRaiderComponent donor, EntityUid? gun, bool needsHealing)
    {
        EntityUid? spare = null;
        var count = 0;
        foreach (var item in donor.Inventory)
        {
            if (TerminatingOrDeleted(item) || !IsPersonalItem(donorUid, item)
                || !(needsHealing && TreatmentValue(receiver, item) > 0
                || gun is { } weapon && IsMagazineFor(item, weapon)))
                continue;

            spare = item;
            if (++count == 2)
                return spare;
        }

        return null;
    }

    private void RunLoot(Entity<AutonomousRaiderComponent> npc, EntityUid target, EntityUid? desired)
    {
        if (desired is { } loot && _mobState.IsDead(target))
        {
            RunCorpseLoot(npc, target, loot);
            return;
        }

        if (desired is { } shared && TryComp(target, out AutonomousRaiderComponent? donor) && donor.Raid == npc.Comp.Raid)
        {
            if (IsOperative(target) && Trust(donor, npc) >= .29f
                && donor.Hostile == null && TryPrepareHand((target, donor), shared) && _hands.TryDrop(target, shared)
                && TryPrepareHand(npc, shared))
            {
                if (HasComp<BallisticAmmoProviderComponent>(shared)
                    && donor.IssuedMagazines.Remove(shared)
                    && !npc.Comp.IssuedMagazines.Contains(shared))
                    npc.Comp.IssuedMagazines.Add(shared);

                donor.Trust[npc] = Math.Min(1f, Trust(donor, npc) + .06f);
                npc.Comp.Trust[target] = Math.Min(1f, Trust(npc.Comp, target) + .12f);
                QueueCue(npc.Comp, RaidCue.Thanks, target);
            }

            return;
        }

        if (TryComp(target, out EntityStorageComponent? crate))
        {
            if (!SelectFreeRaidHand(npc) && _hands.GetActiveItem(npc.Owner) is { } held)
                TryStow(npc, held);

            if (SelectFreeRaidHand(npc) && _entityStorage.TryOpenStorage(npc, target, silent: true))
                npc.Comp.NextDecision = _time.CurTime;
            else if (desired is { } emag && HasComp<EmagComponent>(emag) && TryPrepareHand(npc, emag))
            {
                _interaction.UserInteraction(npc, Transform(target).Coordinates, target);
                SelectFreeRaidHand(npc);
                _entityStorage.TryOpenStorage(npc, target, silent: true);
            }

            npc.Comp.FailedTarget = target;
            npc.Comp.RetryTargetAfter = _time.CurTime + TimeSpan.FromSeconds(12);
            return;
        }

        if (HasComp<GunComponent>(target) || HasComp<BallisticAmmoProviderComponent>(target))
        {
            if (TryComp(npc.Comp.Raid, out AutonomousRaidComponent? raid) && IsRaidPeerArmament(npc, raid, target))
                return;

            var carried = IsPersonalItem(npc, target)
                ? TryPrepareCombatHand(npc, target)
                : TryPickupRaidGroundItem(npc, target, FindGun(npc));
            if (!carried)
            {
                npc.Comp.FailedTarget = target;
                npc.Comp.RetryTargetAfter = _time.CurTime + TimeSpan.FromSeconds(4);
                return;
            }

            if (HasComp<BallisticAmmoProviderComponent>(target))
                TryCarrySpare(npc, target);

            ReadInventory(npc);
            QueueCue(npc.Comp, RaidCue.Equipment);
            return;
        }

        if (!TryPrepareHand(npc, target))
            return;

        if (IsRaidCredential(target))
        {
            EquipLootedRaidCredential(npc, target);
            return;
        }

        if (TryUpgradeClothing(npc, target))
        {
            QueueCue(npc.Comp, RaidCue.Equipment);
            return;
        }

        if (HasComp<GasTankComponent>(target))
            TryConnectAir(npc);
        if (!HasComp<GunComponent>(target))
            TryStow(npc, target);

        QueueCue(npc.Comp, RaidCue.Equipment);
    }

    private bool SelectFreeRaidHand(EntityUid uid)
    {
        if (!_hands.TryGetEmptyHand((uid, null), out var hand))
            return false;

        _hands.TrySetActiveHand((uid, null), hand);
        return true;
    }

    private bool TryPrepareHand(Entity<AutonomousRaiderComponent> npc, EntityUid item)
    {
        if (TerminatingOrDeleted(item))
            return false;
        if (_hands.TrySelect(npc, item))
            return true;

        var heldByRaider = IsPersonalItem(npc, item);
        if (!heldByRaider && (_containers.IsEntityInContainer(item) || !_interaction.InRangeUnobstructed(npc.Owner, item)))
            return false;

        if (!SelectFreeRaidHand(npc))
        {
            if (!TryFreeCombatHand(npc, null) || !SelectFreeRaidHand(npc))
                return false;
        }

        if (heldByRaider && _inventory.TryGetContainingSlot(item, out var slot) && Transform(item).ParentUid == npc.Owner)
        {
            if (!_inventory.TryUnequip(npc, slot.Name, force: false))
                return false;
        }

        var pickedUp = _hands.TryPickupAnyHand(npc, item) && _hands.TrySelect(npc, item);
        if (pickedUp && !npc.Comp.Inventory.Contains(item))
            npc.Comp.Inventory.Add(item);
        return pickedUp;
    }

    private bool IsPersonalItem(EntityUid npc, EntityUid item)
    {
        if (_hands.IsHolding(npc, item))
            return true;

        var parent = item;
        for (var depth = 0; depth < 5; depth++)
        {
            if (!_containers.TryGetContainingContainer(parent, out var container)
                || TryComp(container.Owner, out LockComponent? itemLock) && itemLock.Locked)
                return false;

            parent = container.Owner;
            if (parent == npc)
                return true;
        }

        return false;
    }

    private bool TryStow(Entity<AutonomousRaiderComponent> npc, EntityUid item)
    {
        foreach (var slot in StorageSlots)
        {
            if (!_inventory.TryGetSlotEntity(npc, slot, out var backpack) || !TryComp(backpack, out StorageComponent? storage)
                || !_storage.Insert(backpack.Value, item, out _, npc, storage))
                continue;

            return true;
        }

        return false;
    }

    private bool TryUnblockDoor(Entity<AutonomousRaiderComponent> npc)
    {
        if (!TryComp(npc, out NPCSteeringComponent? steering))
            return false;

        var count = 0;
        foreach (var node in steering.CurrentPath)
        {
            if (++count > 3)
                break;

            if ((node.Data.Flags & Content.Shared.NPC.PathfindingBreadcrumbFlag.Door) == 0
                || !TryComp(node.GraphUid, out MapGridComponent? grid))
                continue;

            foreach (var target in _map.GetLocalAnchoredEntities(node.GraphUid, grid, node.Box))
            {
                if (TryWorkNearbyDoor(npc, target))
                    return true;
            }
        }

        // No path can be reported before the door ever appears in CurrentPath.
        if (steering.Status != SteeringStatus.NoPath && steering.CurrentPath.Count != 0)
            return false;

        var xform = Transform(npc);
        if (xform.GridUid is not { } gridUid || _transform.GetGrid(steering.Coordinates) != gridUid)
            return false;

        var origin = _transform.WithEntityId(xform.Coordinates, gridUid).Position;
        var destination = _transform.WithEntityId(steering.Coordinates, gridUid).Position;
        EntityUid? nearest = null;
        var best = float.PositiveInfinity;
        foreach (var candidate in npc.Comp.KnownDoors)
        {
            if (candidate.Value.Cost <= 0 || TerminatingOrDeleted(candidate.Key)
                || _transform.GetGrid(candidate.Value.Position) != gridUid
                || !TryComp(candidate.Key, out DoorComponent? door) || door.State == DoorState.Open)
                continue;

            var center = _transform.WithEntityId(candidate.Value.Position, gridUid).Position;
            var distance = Vector2.DistanceSquared(origin, center);
            if (distance >= best || !IsImmediateRouteDoor(origin, destination, center)
                || !_interaction.InRangeUnobstructed(npc.Owner, candidate.Key))
                continue;

            nearest = candidate.Key;
            best = distance;
        }

        return nearest is { } blocked && TryWorkNearbyDoor(npc, blocked);
    }

    internal static bool IsImmediateRouteDoor(Vector2 origin, Vector2 destination, Vector2 center)
    {
        var route = destination - origin;
        var offset = center - origin;
        var length = route.LengthSquared();
        if (length < .01f || offset.LengthSquared() > 2.25f)
            return false;

        var along = Vector2.Dot(offset, route) / length;
        return along > 0f && along <= 1f && (offset - along * route).LengthSquared() <= .25f;
    }

    private bool TryWorkNearbyDoor(Entity<AutonomousRaiderComponent> npc, EntityUid target)
    {
        return TryComp(target, out DoorComponent? door) && door.State != DoorState.Open
            && !EntityManager.IsQueuedForDeletion(target)
            && _interaction.InRangeUnobstructed(npc.Owner, target)
            && OperateDoor(npc, target, door);
    }

    private float Damage(EntityUid uid)
    {
        return TryComp(uid, out DamageableComponent? damage) ? _damageable.GetTotalDamage((uid, damage)).Float() : 0f;
    }

    private void ScoreSurvival(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TransformComponent xform,
        float damage, EntityUid? threat, TimeSpan now, ref RaidOrder order)
    {
        var bleeding = CompOrNull<BloodstreamComponent>(npc)?.BleedAmount ?? 0f;
        var recovering = npc.Comp.NeedsTreatment;
        npc.Comp.NeedsTreatment = damage >= 17 || bleeding >= .5f;
        if (recovering && !npc.Comp.NeedsTreatment)
            QueueCue(npc.Comp, RaidCue.Stabilized);
        if (npc.Comp.NeedsTreatment && bleeding >= 1.5f)
            QueueCue(npc.Comp, RaidCue.Bleeding);

        if (npc.Comp.NeedsTreatment && TrySelectTreatment(npc, npc, out var treatment))
        {
            var score = 45 + damage * .67f + bleeding * 9f + npc.Comp.Caution * 10f;
            if (threat != null && damage < 45 && bleeding < 1.5f)
                score -= 28;
            Consider(ref order, new RaidOrder(RaidIntent.Treat, score, xform.Coordinates, npc, treatment));
        }

        if (npc.Comp.CasualtyPatient is { } assigned && npc.Comp.Target == assigned && !npc.Comp.NeedsAir)
            Consider(ref order, new RaidOrder(RaidIntent.Rescue, ContinuingCasualtyRescueScore, npc.Comp.Destination, assigned));

        foreach (var member in raid.Members)
        {
            if (member == npc.Owner || !npc.Comp.Observations.TryGetValue(member, out var observation)
                || now - observation.SeenAt > TimeSpan.FromSeconds(3)
                || !TryComp(member, out AutonomousRaiderComponent? ally))
                continue;

            var critical = _mobState.IsCritical(member);
            if (!ally.NeedsTreatment && !critical || critical && ally.CasualtyRescuer != null)
                continue;

            var relationship = Trust(npc.Comp, member);
            var score = 41 + npc.Comp.MedicalSkill * 17 + relationship * 10 + (critical ? 28 : 0);
            if (threat != null)
                score -= 16 * (1f - npc.Comp.Courage);
            var hasTreatment = TrySelectTreatment(npc, member, out var medical);
            if (hasTreatment)
                ConsiderSquadTask(npc, raid, now, ref order, new RaidOrder(RaidIntent.Treat, score, observation.Position, member, medical));

            if (critical)
                ScoreCasualtyRescue(npc, raid, (member, ally), observation.Position, hasTreatment, threat, now, ref order);
        }

        var retreat = npc.Comp.NeedsAir || damage > 53f + 24f * npc.Comp.Courage
            || threat != null && npc.Comp.Stress > .84f && npc.Comp.Courage < .55f;
        if (retreat || now < npc.Comp.RetreatUntil)
        {
            var fallback = raid.Rendezvous;
            if (xform.GridUid == raid.Shuttle)
                fallback = raid.SupplyPosition ?? npc.Comp.LastSafePosition;
            else if (npc.Comp.NeedsAir && npc.Comp.LastSafePosition is { } safe
                && xform.Coordinates.TryDistance(EntityManager, safe, out var distance) && distance < 13f)
                fallback = safe;

            if (fallback is { } position && (!xform.Coordinates.TryDistance(EntityManager, position, out var left) || left > 1.6f))
            {
                if (retreat && now >= npc.Comp.RetreatUntil)
                    QueueCue(npc.Comp, RaidCue.Retreat);
                if (retreat)
                    npc.Comp.RetreatUntil = now + TimeSpan.FromSeconds(6);

                Consider(ref order, new RaidOrder(RaidIntent.Move, npc.Comp.NeedsAir ? 125f : 98f, position));
            }
        }

        if (threat is { } enemy && damage > 65f && npc.Comp.Stress > .72f && npc.Comp.Courage < .5f
            && (npc.Comp.FailedMoves > 2 || (order.Intent == RaidIntent.Fight && FindGun(npc) == null))
            && CanSee(npc, enemy, 5f))
        {
            Consider(ref order, new RaidOrder(RaidIntent.Surrender, 145));
        }
    }

    private float TreatmentValue(EntityUid target, EntityUid item)
    {
        if (TerminatingOrDeleted(item))
            return 0;

        if (TryComp(item, out HealingComponent? treatment))
        {
            if (!TryComp(target, out DamageableComponent? injuries) || treatment.Damage == null)
                return 0;

            var value = 0f;
            var current = _damageable.GetAllDamage((target, injuries));
            foreach (var (kind, healing) in treatment.Damage.DamageDict)
            {
                if (healing < 0 && current.DamageDict.TryGetValue(kind, out var injury))
                    value += Math.Min(-healing.Float(), injury.Float());
            }

            var bleed = CompOrNull<BloodstreamComponent>(target)?.BleedAmount ?? 0;
            return value + Math.Min(bleed, -treatment.BloodlossModifier) * 10f;
        }

        if (TryComp(item, out DefibrillatorComponent? defib) && defib.CanDefibCrit && _mobState.IsCritical(target))
            return 20f;

        if (!HasComp<RaidMedicalSupplyComponent>(item) || !TryComp(item, out InjectorComponent? injector)
            || !_solutions.TryGetSolution(item, injector.SolutionName, out _, out var solution) || solution.Volume <= 0)
            return 0;

        return Damage(target) > 29 ? 15 : 0;
    }

    private bool TrySelectTreatment(Entity<AutonomousRaiderComponent> npc, EntityUid target, out EntityUid? treatment)
    {
        treatment = null;
        var best = 0f;
        foreach (var item in npc.Comp.Inventory)
        {
            if (!IsPersonalItem(npc, item))
                continue;

            var value = TreatmentValue(target, item);
            if (value <= best)
                continue;

            best = value;
            treatment = item;
        }

        return treatment != null;
    }

    private void RunTreatment(Entity<AutonomousRaiderComponent> npc, EntityUid target, EntityUid? tool)
    {
        if (tool is not { } item || TreatmentValue(target, item) <= 0 || !TryPrepareHand(npc, item))
            return;

        if (HasComp<DefibrillatorComponent>(item)
            && TryComp(item, out Content.Shared.Item.ItemToggle.Components.ItemToggleComponent? toggle) && !toggle.Activated)
        {
            _hands.TryUseItemInHand(npc);
            return;
        }

        QueueCue(npc.Comp, RaidCue.Treating, target);
        _interaction.UserInteraction(npc, Transform(target).Coordinates, target);
        if (TryComp(target, out AutonomousRaiderComponent? patient) && target != npc.Owner)
        {
            patient.Trust[npc] = Math.Min(1f, Trust(patient, npc) + .08f);
            npc.Comp.Trust[target] = Math.Min(1f, Trust(npc.Comp, target) + .02f);
        }
    }
}

[RegisterComponent]
public sealed partial class RaidMedicalSupplyComponent : Component;
