// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Linq;
using System.Numerics;
using Content.Server.NPC.HTN;
using Content.Shared.Clothing.Components;
using Content.Shared.Explosion.Components;
using Content.Shared.Hands.Components;
using Content.Shared.Interaction;
using Content.Shared.Item;
using Content.Shared.Mobs.Components;
using Content.Shared.Physics;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.Standing;
using Content.Shared.Tag;
using Content.Shared.Trigger.Components;
using Content.Shared.Trigger.Components.Triggers;
using Content.Shared.Weapons.Melee;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Content.Shared.Wieldable;
using Content.Shared.Wieldable.Components;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Containers;
using Robust.Shared.Physics.Components;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private SharedGunSystem _guns = default!;
    [Dependency] private SharedMeleeWeaponSystem _melee = default!;
    [Dependency] private SharedWieldableSystem _wield = default!;
    [Dependency] private RotateToFaceSystem _face = default!;
    [Dependency] private StandingStateSystem _standing = default!;
    [Dependency] private TagSystem _raidWeaponTags = default!;

    private static readonly ProtoId<TagPrototype> RaidCombatKnifeTag = "CombatKnife";
    private static readonly ProtoId<TagPrototype> RaidKnifeTag = "Knife";

    private void RunCombat(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, float frameTime)
    {
        var now = _time.CurTime;
        if (ContinueCombatReload(npc, raid, now))
            return;

        if (npc.Comp.Target is not { } target || TerminatingOrDeleted(target)
            || !IsNuclearDiskDefender(raid, target) && (!_mobState.IsAlive(target) || IsProtectedHostage(target)))
        {
            StopMoving(npc);
            return;
        }

        var xform = Transform(npc);
        var sight = npc.Comp.Role == RaidRole.Scout ? SightRange + 1f : SightRange;
        if (_containers.IsEntityInContainer(target) || !CanSee(npc, target, sight))
        {
            if (npc.Comp.IssuedWeapon is { } primary && !IsCombatGunDeferred(npc.Comp, primary, now)
                && IsPersonalItem(npc, primary) && _guns.GetAmmoCount(primary) == 0
                && TryStartCombatReload(npc, raid, xform, target, primary, 0, 0f, now))
            {
                ContinueCombatReload(npc, raid, now);
                return;
            }

            RunContactSweep(npc, raid, xform, target, now);
            return;
        }

        var targetTransform = Transform(target);
        if (npc.Comp.Hostile != target || npc.Comp.ContactSearchPoint != null
            || now - npc.Comp.LastHostileAt >= TimeSpan.FromSeconds(.3))
            RememberVisibleContact(npc.Comp, target, ContactPosition(targetTransform), now);

        var position = targetTransform.Coordinates;
        if (!xform.Coordinates.TryDistance(EntityManager, position, out var distance))
            return;

        if (now < npc.Comp.CombatReactionUntil)
            return;

        var gun = FindGun(npc, now);

        if (gun is { } weapon && TryComp(weapon, out GunComponent? firearm))
        {
            var rounds = _guns.GetAmmoCount(weapon);
            if (TryStartCombatReload(npc, raid, xform, target, weapon, rounds, distance, now))
            {
                ContinueCombatReload(npc, raid, now);
                return;
            }

            if (rounds > 0)
            {
                if (!CanStartAction(npc))
                    return;

                if (_hands.GetActiveItem(npc.Owner) != weapon
                    && (npc.Comp.DoorBreakTarget == null || now >= npc.Comp.DoorBreakTouch + TimeSpan.FromSeconds(1.6))
                    && !TryPrepareCombatHand(npc, weapon))
                {
                    DeferCombatGun(npc.Comp, weapon, now);
                    RunMelee(npc, raid, target, position, now);
                    return;
                }

                var clear = _interaction.InRangeUnobstructed(npc.Owner, target, SightRange,
                    CollisionGroup.Impassable | CollisionGroup.InteractImpassable);
                if (!clear)
                {
                    TryMoveTo(npc, raid, position, 1.25f);
                    return;
                }

                var targetPosition = _transform.GetWorldPosition(target);
                var origin = _transform.GetWorldPosition(xform);
                var world = targetPosition - origin;
                if (!SafeLineOfFire(npc, target, world, origin, firearm))
                {
                    if (!SeekFirePosition(npc, raid, xform, target, targetPosition, firearm, now))
                        RunMelee(npc, raid, target, position, now);
                    return;
                }

                npc.Comp.FirePosition = null;
                StopMoving(npc);
                if (now < npc.Comp.NextAction || !_guns.CanShoot(firearm))
                    return;

                if (!TryReadyCombatGun(npc, weapon))
                {
                    DeferCombatGun(npc.Comp, weapon, now);
                    RunMelee(npc, raid, target, position, now);
                    return;
                }

                if (TryUseGrenade(npc, raid, target, distance, now))
                    return;

                if (!_face.TryRotateTo(npc, world.ToWorldAngle(), frameTime, new Angle(.12), 6f + npc.Comp.CombatSkill * 5, xform))
                    return;

                if (TryComp(weapon, out ChamberMagazineAmmoProviderComponent? chamber) && chamber.BoltClosed is { } closed
                    && (!closed || _slots.GetItemOrNull(weapon, SharedGunSystem.ChamberSlot) == null))
                {
                    if (closed)
                        _guns.SetBoltClosed(weapon, chamber, false, npc);
                    _guns.SetBoltClosed(weapon, chamber, true, npc);
                    if (chamber.BoltClosed != true || _slots.GetItemOrNull(weapon, SharedGunSystem.ChamberSlot) == null)
                        DeferCombatGun(npc.Comp, weapon, now);
                    npc.Comp.NextAction = now + TimeSpan.FromSeconds(.42);
                    return;
                }

                _combatMode.SetInCombatMode(npc, true);
                if (_guns.AttemptShoot(npc, (weapon, firearm), position, target))
                {
                    npc.Comp.ShotsAccepted++;
                    npc.Comp.NextAction = now + TimeSpan.FromSeconds(.5 - .27 * npc.Comp.CombatSkill);
                }
                else
                {
                    DeferCombatGun(npc.Comp, weapon, now);
                    RunMelee(npc, raid, target, position, now);
                }
                return;
            }
        }

        RunMelee(npc, raid, target, position, now);
    }

    private bool TryReadyCombatGun(Entity<AutonomousRaiderComponent> npc, EntityUid weapon)
    {
        if (!TryPrepareCombatHand(npc, weapon))
            return false;

        if (!TryComp(weapon, out WieldableComponent? grip) || grip.Wielded)
            return true;

        var required = HasComp<GunRequiresWieldComponent>(weapon);
        return (!required || TryFreeCombatHand(npc, weapon)) && (_wield.TryWield(weapon, grip, npc) || !required);
    }

    private static bool IsCombatGunDeferred(AutonomousRaiderComponent state, EntityUid gun, TimeSpan now)
    {
        foreach (var entry in state.DeferredCombatGuns)
        {
            if (entry.Gun == gun && now < entry.Until)
                return true;
        }

        return false;
    }

    private static void DeferCombatGun(AutonomousRaiderComponent state, EntityUid gun, TimeSpan now)
    {
        var deferred = state.DeferredCombatGuns;
        for (var i = deferred.Count - 1; i >= 0; i--)
        {
            if (deferred[i].Gun == gun || now >= deferred[i].Until)
                deferred.RemoveAt(i);
        }

        if (deferred.Count == 4)
            deferred.RemoveAt(0);

        deferred.Add((gun, now + TimeSpan.FromSeconds(3)));
    }

    private EntityUid? FindGun(Entity<AutonomousRaiderComponent> npc, TimeSpan? engagement = null)
    {
        EntityUid? best = null;
        var bestValue = float.NegativeInfinity;
        if (npc.Comp.IssuedWeapon is { } issued && (engagement == null || !IsCombatGunDeferred(npc.Comp, issued, engagement.Value))
            && TryComp(issued, out GunComponent? issuedGun)
            && IsPersonalItem(npc, issued))
        {
            best = issued;
            bestValue = GunValue(issued, issuedGun);
            if (_guns.GetAmmoCount(issued) == 0 && HasCompatibleMagazine(npc, issued))
                bestValue += 10f;
        }

        foreach (var item in npc.Comp.Inventory)
        {
            if (!TryComp(item, out GunComponent? gun) || engagement is { } now && IsCombatGunDeferred(npc.Comp, item, now)
                || !IsPersonalItem(npc, item))
                continue;

            var value = GunValue(item, gun);
            if (_guns.GetAmmoCount(item) == 0 && HasCompatibleMagazine(npc, item))
                value += 10f;
            if (value <= bestValue)
                continue;

            bestValue = value;
            best = item;
        }

        return best;
    }

    private float GunValue(EntityUid uid, GunComponent gun)
    {
        var rounds = _guns.GetAmmoCount(uid);
        return rounds == 0 ? 0f : 20f + Math.Min(rounds, 24) * .22f + gun.FireRateModified;
    }

    private bool IsBetterGun(Entity<AutonomousRaiderComponent> npc, EntityUid candidate, EntityUid? current)
    {
        return npc.Comp.Hostile == null && TryComp(candidate, out GunComponent? gun)
            && TryComp(current, out GunComponent? existing) && _guns.GetAmmoCount(candidate) > 0
            && GunValue(candidate, gun) > GunValue(current.Value, existing) + 2.5f;
    }

    private bool IsMagazineFor(EntityUid item, EntityUid weapon, int minimumRounds = 1)
    {
        return item != weapon && HasComp<BallisticAmmoProviderComponent>(item)
            && _guns.GetAmmoCount(item) >= minimumRounds
            && _slots.TryGetSlot(weapon, SharedGunSystem.MagazineSlot, out var slot)
            && slot.Item != item && _slots.CanInsert(weapon, item, null, slot, swap: true);
    }

    private IEnumerable<EntityUid> EnumerateRaidSpareCandidates(AutonomousRaiderComponent npc)
    {
        foreach (var magazine in npc.IssuedMagazines)
            yield return magazine;

        foreach (var item in npc.Inventory)
        {
            if (!npc.IssuedMagazines.Contains(item))
                yield return item;
        }
    }

    private bool HasCompatibleMagazine(Entity<AutonomousRaiderComponent> npc, EntityUid weapon, int minimumRounds = 1)
    {
        foreach (var candidate in EnumerateRaidSpareCandidates(npc.Comp))
        {
            if (!TerminatingOrDeleted(candidate) && IsPersonalItem(npc, candidate) && IsMagazineFor(candidate, weapon, minimumRounds))
                return true;
        }

        return false;
    }

    private bool TryReload(Entity<AutonomousRaiderComponent> npc, EntityUid weapon, int minimumRounds = 1)
    {
        if (!_slots.TryGetSlot(weapon, SharedGunSystem.MagazineSlot, out var slot) || !TryPrepareCombatHand(npc, weapon))
            return false;

        if (TryComp(weapon, out WieldableComponent? wield) && wield.Wielded)
            _wield.TryUnwield(weapon, wield, npc);

        foreach (var magazine in EnumerateRaidSpareCandidates(npc.Comp))
        {
            if (TerminatingOrDeleted(magazine) || !IsPersonalItem(npc, magazine) || !IsMagazineFor(magazine, weapon, minimumRounds))
                continue;

            if (!TryReadySpare(npc, weapon, magazine))
                continue;

            EntityUid? ejected = null;
            if (slot.HasItem && !_slots.TryEject(weapon, slot, npc, out ejected))
            {
                _hands.TrySelect(npc, weapon);
                return false;
            }

            var inserted = _slots.TryInsertFromHand(weapon, slot, npc);
            if (ejected is { } previous)
            {
                if (!inserted)
                    _slots.TryInsert(weapon, slot, previous, npc);
                else if (IsMagazineFor(previous, weapon) && TryCarrySpare(npc, previous) && !npc.Comp.IssuedMagazines.Contains(previous))
                    npc.Comp.IssuedMagazines.Add(previous);
            }

            _hands.TrySelect(npc, weapon);
            return inserted;
        }

        QueueCue(npc.Comp, RaidCue.Supplies);
        return false;
    }

    private bool TryReadySpare(Entity<AutonomousRaiderComponent> npc, EntityUid weapon, EntityUid magazine)
    {
        return TryPrepareCombatHand(npc, magazine, weapon);
    }

    private bool TryPrepareCombatHand(Entity<AutonomousRaiderComponent> npc, EntityUid item, EntityUid? keep = null)
    {
        if (TerminatingOrDeleted(item) || !IsPersonalItem(npc, item))
            return false;

        if (_hands.TrySelect(npc, item))
            return true;

        if (!TryFreeCombatHand(npc, keep))
            return false;

        return TryPrepareHand(npc, item) && _hands.GetActiveItem(npc.Owner) == item;
    }

    private bool TryPickupRaidGroundItem(Entity<AutonomousRaiderComponent> npc, EntityUid item, EntityUid? keep = null)
    {
        if (TerminatingOrDeleted(item) || _containers.IsEntityInContainer(item)
            || !_blocker.CanPickup(npc.Owner, item)
            || !_interaction.InRangeUnobstructed(npc.Owner, item)
            || !TryFreeCombatHand(npc, keep))
            return false;

        if (!_hands.TryPickupAnyHand(npc, item) || !_hands.TrySelect(npc, item))
            return false;

        ReadInventory(npc);
        if (!npc.Comp.Inventory.Contains(item))
            npc.Comp.Inventory.Add(item);
        return IsPersonalItem(npc, item);
    }

    private bool TryFreeCombatHand(Entity<AutonomousRaiderComponent> npc, EntityUid? keep)
    {
        if (_hands.TryGetEmptyHand(npc.Owner, out _))
            return true;

        EntityUid? diskOrPack = null;
        if (TryComp(npc.Comp.Raid, out AutonomousRaidComponent? raid) && raid.NuclearDisk is { } disk
            && TryGetRaidItemAccess(disk, out var owner, out var outer, out _) && owner == npc.Owner)
            diskOrPack = outer;

        foreach (var held in _hands.EnumerateHeld(npc.Owner).ToArray())
        {
            if (held == keep)
                continue;

            if (held == diskOrPack)
            {
                if (TryStow(npc, held) && _hands.TryGetEmptyHand(npc.Owner, out _))
                    return true;

                continue;
            }

            if (TryComp(held, out WieldableComponent? wield) && wield.Wielded)
            {
                if (!_wield.TryUnwield(held, wield, npc))
                    continue;

                if (_hands.TryGetEmptyHand(npc.Owner, out _))
                    return true;
            }

            var secured = HasComp<GunComponent>(held)
                ? TrySecureIssuedWeapon(npc, held)
                : TryStow(npc, held) || _hands.TryDrop(npc.Owner, held);
            if (secured && _hands.TryGetEmptyHand(npc.Owner, out _))
                return true;
        }

        return false;
    }

    private bool IsRaidMeleeWeapon(EntityUid item)
    {
        return HasComp<ItemComponent>(item)
            && !HasComp<ClothingComponent>(item)
            && !HasComp<GunComponent>(item)
            && TryComp(item, out MeleeWeaponComponent? melee)
            && !melee.MustBeEquippedToUse
            && (_raidWeaponTags.HasTag(item, RaidCombatKnifeTag) || _raidWeaponTags.HasTag(item, RaidKnifeTag));
    }

    private void RunMelee(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, EntityUid target,
        EntityCoordinates position, TimeSpan now)
    {
        if (!_interaction.InRangeUnobstructed(npc.Owner, target, 1.65f))
        {
            TryMoveTo(npc, raid, position, 1.12f, target, 1.5f);
            return;
        }

        if (!_blocker.CanAttack(npc))
            return;

        EntityUid? knife = null;
        foreach (var item in npc.Comp.Inventory)
        {
            if (!IsRaidMeleeWeapon(item) || !IsPersonalItem(npc, item))
                continue;

            knife = item;
            if (_raidWeaponTags.HasTag(item, RaidCombatKnifeTag))
                break;
        }

        if (knife is { } ownedKnife && !TryPrepareCombatHand(npc, ownedKnife))
            knife = null;

        if (knife == null && !SelectFreeRaidHand(npc))
        {
            if (!TryFreeCombatHand(npc, null) || !SelectFreeRaidHand(npc))
                return;
        }

        if (!_melee.TryGetWeapon(npc, out var weapon, out var melee)
            || weapon != npc.Owner && weapon != knife
            && (!_inventory.TryGetSlotEntity(npc, "gloves", out var gloves) || gloves != weapon))
            return;

        if (!_interaction.InRangeUnobstructed(npc.Owner, target, melee.Range))
        {
            TryMoveTo(npc, raid, position, melee.Range * .75f, target, melee.Range);
            return;
        }

        StopMoving(npc);
        if (now < npc.Comp.NextAction || now < melee.NextAttack)
            return;

        _combatMode.SetInCombatMode(npc, true);
        if (_melee.AttemptLightAttack(npc, weapon, melee, target))
            npc.Comp.NextAction = now + TimeSpan.FromSeconds(.86 - npc.Comp.CombatSkill * .34);
    }

    private bool TryUseGrenade(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, EntityUid target,
        float distance, TimeSpan now)
    {
        if (distance is < 5.8f or > 9f || now < npc.Comp.NextGrenade ||
            (npc.Comp.VisibleHostiles.Count < 2 && npc.Comp.Role != Content.Shared.SS220.AutonomousRaid.RaidRole.Assault))
            return false;

        var targetCoords = Transform(target).Coordinates;
        var shot = _transform.ToMapCoordinates(targetCoords).Position - _transform.GetWorldPosition(npc);
        if (!SafeLineOfFire(npc, target, shot, _transform.GetWorldPosition(npc)))
            return false;

        foreach (var entity in npc.Comp.Nearby)
        {
            if (IsProtectedHostage(entity) && TryComp(entity, out TransformComponent? hostage)
                && hostage.Coordinates.TryDistance(EntityManager, targetCoords, out var hostageDistance) && hostageDistance < 5.25f)
                return false;
        }

        foreach (var ally in raid.Members)
        {
            if (ally != npc.Owner && npc.Comp.Observations.TryGetValue(ally, out var known)
                && now - known.SeenAt < TimeSpan.FromSeconds(4)
                && known.Position.TryDistance(EntityManager, targetCoords, out var separation) && separation < 5.25f)
                return false;
        }

        foreach (var item in npc.Comp.Inventory)
        {
            if (!HasComp<ItemComponent>(item) || !HasComp<TriggerOnUseComponent>(item)
                || !TryComp(item, out TimerTriggerComponent? timer) || timer.NextTrigger != TimeSpan.Zero
                || timer.Delay < TimeSpan.FromSeconds(1.5) || !IsPersonalItem(npc, item))
                continue;

            if (HasComp<ExplosiveComponent>(item) && distance < 7f)
                continue;

            if (!TryPrepareCombatHand(npc, item))
                return false;

            if (!_blocker.CanThrow(npc, item) || !TryComp(npc, out HandsComponent? hands) || now < hands.NextThrowTime)
                return false;

            if (!_hands.TryUseItemInHand(npc))
                return false;

            npc.Comp.NextGrenade = now + TimeSpan.FromSeconds(32);
            npc.Comp.NextAction = now + TimeSpan.FromSeconds(1.1);
            if (!_hands.ThrowHeldItem(npc, targetCoords))
                _hands.TryDrop(npc.Owner, item);

            return true;
        }

        return false;
    }

    private void RunSurrender(Entity<AutonomousRaiderComponent> npc)
    {
        if (npc.Comp.Surrendered)
            return;

        npc.Comp.Surrendered = true;
        _combatMode.SetInCombatMode(npc, false);
        _standing.Down(npc);
        CancelPull(npc);
        if (TryComp(npc, out HandsComponent? hands))
        {
            foreach (var hand in hands.Hands.Keys)
                _hands.TryDrop(npc.Owner, hand);
        }

        QueueCue(npc.Comp, RaidCue.Surrender);
        npc.Comp.NextDecision = _time.CurTime;
    }
}
