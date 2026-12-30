// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Access.Components;
using Content.Shared.Access;
using Content.Shared.DoAfter;
using Content.Shared.Emag.Components;
using Content.Shared.Lock;
using Content.Shared.PDA;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.Storage;
using Content.Shared.Strip.Components;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private bool IsRaidCredential(EntityUid item)
    {
        return HasComp<IdCardComponent>(item)
            || TryComp(item, out PdaComponent? pda) && HasComp<IdCardComponent>(pda.ContainedId);
    }

    private void ScoreCorpseLoot(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TransformComponent xform,
        TimeSpan now, ref RaidOrder order)
    {
        var state = npc.Comp;
        if (state.VisibleHostiles.Count != 0 || state.NeedsAir || state.CasualtyPatient != null
            || !IsOnAssaultStation(raid, npc.Owner))
            return;

        if (state.CorpseLootItem is { } pending && now < state.CorpseLootUntil
            && state.Target is { } body && _mobState.IsDead(body) && state.Intent == RaidIntent.Loot
            && TryComp(npc, out DoAfterComponent? doing) && doing.DoAfters.Count > 0)
        {
            Consider(ref order, new RaidOrder(RaidIntent.Loot, 103f, state.Destination, body, pending));
            return;
        }

        // A blocked objective can justify a detour for a key that opens a known door.
        var needsRouteAccess = raid.Mission.Kind == RaidMission.Nuclear && raid.MissionActor == npc.Owner
            && (state.FailedMoves > 0 || now < state.RouteBlockedUntil);
        if (order.Score >= 80f && !needsRouteAccess)
            return;

        var gun = FindGun(npc);
        var needsAmmo = gun == null || _guns.GetAmmoCount(gun.Value) <= 2 && !HasCompatibleMagazine(npc, gun.Value);
        HashSet<ProtoId<AccessLevelPrototype>>? ownedAccess = null;
        var best = order.Score;
        RaidOrder selected = default;
        foreach (var (candidate, seen) in state.Observations)
        {
            if (now - seen.SeenAt > TimeSpan.FromSeconds(4) || candidate == npc.Owner
                || candidate == state.FailedTarget && now < state.RetryTargetAfter
                || !xform.Coordinates.TryDistance(EntityManager, seen.Position, out var distance) || distance > 7.5f)
                continue;

            if (!_mobState.IsDead(candidate))
            {
                if (!_containers.IsEntityInContainer(candidate) && IsRaidCredential(candidate) && CanSee(npc, candidate, SightRange))
                    ScoreRaidLootItem(npc, null, candidate, seen.Position, distance, gun, needsAmmo, needsRouteAccess,
                        ref ownedAccess, ref best, ref selected);

                continue;
            }

            if (!HasComp<StrippableComponent>(candidate) || !CanSee(npc, candidate, SightRange)
                || _containers.IsEntityInContainer(candidate))
                continue;

            foreach (var item in _inventory.GetHandOrInventoryEntities(candidate))
            {
                ScoreRaidLootItem(npc, candidate, item, seen.Position, distance, gun, needsAmmo, needsRouteAccess,
                    ref ownedAccess, ref best, ref selected);

                if (!TryComp(item, out StorageComponent? pack) || TryComp(item, out LockComponent? itemLock) && itemLock.Locked)
                    continue;

                var count = 0;
                foreach (var stored in pack.Container.ContainedEntities)
                {
                    if (count++ >= 12)
                        break;

                    ScoreRaidLootItem(npc, candidate, stored, seen.Position, distance + 2.5f, gun, needsAmmo, needsRouteAccess,
                        ref ownedAccess, ref best, ref selected);
                }
            }
        }

        if (selected.Target != null)
            ConsiderSquadTask(npc, raid, now, ref order, selected);
    }

    private void ScoreRaidLootItem(Entity<AutonomousRaiderComponent> npc, EntityUid? body, EntityUid item,
        EntityCoordinates position, float distance, EntityUid? gun, bool needsAmmo, bool needsRouteAccess,
        ref HashSet<ProtoId<AccessLevelPrototype>>? ownedAccess, ref float best, ref RaidOrder selected)
    {
        if (TerminatingOrDeleted(item) || npc.Comp.FailedTarget == item && _time.CurTime < npc.Comp.RetryTargetAfter)
            return;

        float score;
        if (IsRaidCredential(item))
        {
            var access = _access.FindAccessTags(item);
            if (access.Count == 0)
                return;

            if (ownedAccess == null)
            {
                ownedAccess = new HashSet<ProtoId<AccessLevelPrototype>>(_access.FindAccessTags(npc.Owner));
                foreach (var carried in npc.Comp.Inventory)
                {
                    if (IsRaidCredential(carried) && IsPersonalItem(npc, carried))
                        ownedAccess.UnionWith(_access.FindAccessTags(carried));
                }
            }

            var gained = 0;
            foreach (var level in access)
            {
                if (!ownedAccess.Contains(level))
                    gained++;
            }

            if (gained == 0)
                return;

            var doors = CountRaidAccessBenefit(npc, item);
            score = 70f + Math.Min(gained, 14) * .45f + Math.Min(doors, 3) * 2f;
            if (needsRouteAccess && doors > 0)
                score += 31f;
        }
        else if (needsAmmo && (HasComp<GunComponent>(item) && _guns.GetAmmoCount(item) > 0
            || gun is { } weapon && IsMagazineFor(item, weapon)))
            score = 74f;
        else if (npc.Comp.NeedsTreatment && TreatmentValue(npc, item) > 0)
            score = 76f;
        else if (FindClothingUpgrade(npc, item) != null || IsBetterGun(npc, item, gun))
            score = 65f;
        else if (HasComp<EmagComponent>(item) && SelectEmag(npc) == null)
            score = 66f;
        else
            return;

        score -= distance * .65f;
        if (score <= best)
            return;

        best = score;
        selected = new RaidOrder(RaidIntent.Loot, score, position, body ?? item, body != null ? item : null);
    }

    private bool TryStartRaidStrip(Entity<AutonomousRaiderComponent> npc, EntityUid source, EntityUid item)
    {
        if (!HasComp<StrippableComponent>(source) || !CanStartAction(npc) || !PrepareRaidLootHand(npc)
            || !_interaction.InRangeUnobstructed(npc.Owner, source))
            return false;

        StrippingSlotButtonPressed message;
        if (_inventory.TryGetContainingSlot(item, out var slot) && Transform(item).ParentUid == source)
            message = new StrippingSlotButtonPressed(slot.Name, false);
        else if (_hands.IsHolding((source, null), item, out var hand))
            message = new StrippingSlotButtonPressed(hand, true);
        else
            return false;

        message.Actor = npc.Owner;
        RaiseLocalEvent(source, message);
        return TryComp(npc, out DoAfterComponent? doing) && doing.DoAfters.Count > 0;
    }

    private void RunCorpseLoot(Entity<AutonomousRaiderComponent> npc, EntityUid body, EntityUid item)
    {
        if (TerminatingOrDeleted(item) || !TryGetRaidItemAccess(item, out var current, out var outerItem, out _)
            || current != body || !TryStartRaidStrip(npc, body, outerItem))
        {
            npc.Comp.FailedTarget = item;
            npc.Comp.RetryTargetAfter = _time.CurTime + TimeSpan.FromSeconds(8);
            return;
        }

        npc.Comp.CorpseLootItem = item;
        npc.Comp.CorpseLootPack = outerItem != item ? outerItem : null;
        npc.Comp.CorpseLootUntil = _time.CurTime + TimeSpan.FromSeconds(18);
    }

    private void FinishCorpseLoot(Entity<AutonomousRaiderComponent> npc, TimeSpan now)
    {
        var state = npc.Comp;
        if (state.CorpseLootItem is not { } item)
            return;

        if (now >= state.CorpseLootUntil || TerminatingOrDeleted(item))
        {
            state.CorpseLootItem = null;
            state.CorpseLootPack = null;
            return;
        }

        if (!IsPersonalItem(npc, item) || !CanStartAction(npc))
            return;

        var pack = state.CorpseLootPack;
        if (pack is { } bag && !_hands.TrySelect(npc, item)
            && (!PrepareRaidLootHand(npc, bag) || !TryPrepareHand(npc, item)))
            return;

        state.CorpseLootItem = null;
        state.CorpseLootPack = null;
        if (pack is { } removed && _hands.IsHolding(npc.Owner, removed))
            _hands.TryDrop(npc.Owner, removed);

        if (IsRaidCredential(item))
            EquipLootedRaidCredential(npc, item);
        else if (!TryUpgradeClothing(npc, item))
        {
            if (HasComp<BallisticAmmoProviderComponent>(item))
                TryCarrySpare(npc, item);
            else if (!HasComp<GunComponent>(item))
                TryStow(npc, item);
        }

        ReadInventory(npc);
        QueueCue(state, RaidCue.Equipment);
        state.NextDecision = now;
    }

    private void EquipLootedRaidCredential(Entity<AutonomousRaiderComponent> npc, EntityUid credential)
    {
        EntityUid? displaced = null;
        if (_inventory.TryGetSlotEntity(npc, "id", out var equipped))
        {
            if (equipped == credential)
                return;

            // Keep the broader everyday access in the slot unless the new card opens a blocked door.
            if (_access.FindAccessTags(equipped.Value).Count > _access.FindAccessTags(credential).Count
                && CountRaidAccessBenefit(npc, credential, equipped.Value) == 0)
            {
                TryStow(npc, credential);
                ReadInventory(npc);
                npc.Comp.NextDoorSurvey = _time.CurTime;
                return;
            }

            if (!_inventory.TryUnequip(npc, "id", out displaced, silent: true))
                return;
        }

        if (_inventory.TryEquip(npc, credential, "id", silent: true))
        {
            if (displaced is { } old && TryPrepareHand(npc, old))
                TryStow(npc, old);
        }
        else if (displaced is { } old)
            _inventory.TryEquip(npc, old, "id", silent: true);

        ReadInventory(npc);
        npc.Comp.DoorCooldowns.Clear();
        npc.Comp.DoorAttempts.Clear();
        npc.Comp.NextDoorSurvey = _time.CurTime;
        npc.Comp.FailedTarget = null;
        npc.Comp.RetryTargetAfter = TimeSpan.Zero;
        ResetRoute(npc.Comp);
        StopMoving(npc);
    }
}
