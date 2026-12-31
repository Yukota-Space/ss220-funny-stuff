// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Linq;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Wieldable.Components;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private bool SecureRaidWeapons(AutonomousRaidComponent raid)
    {
        var allSecured = true;
        foreach (var member in raid.Members)
        {
            if (!IsOperative(member) || Transform(member).GridUid != raid.Shuttle
                || !TryComp(member, out AutonomousRaiderComponent? operative))
                continue;

            var npc = (member, operative);
            foreach (var held in _hands.EnumerateHeld(member).ToArray())
            {
                if (HasComp<GunComponent>(held))
                {
                    if (TryComp(held, out WieldableComponent? wield) && wield.Wielded)
                        _wield.TryUnwield(held, wield, member);

                    if (!TrySecureIssuedWeapon(npc, held) || _hands.IsHolding(member, held) || !IsPersonalItem(member, held))
                        allSecured = false;
                }
                else if (HasComp<BallisticAmmoProviderComponent>(held) && !TryCarrySpare(member, held))
                    allSecured = false;
            }
            ReadInventory(npc);
        }
        return allSecured;
    }

    private bool IsAccessibleDroppedRaidItem(EntityUid npc, EntityUid item)
    {
        return !TerminatingOrDeleted(item) && !_containers.IsEntityInContainer(item)
            && Transform(npc).MapUid == Transform(item).MapUid
            && (_interaction.InRangeUnobstructed(npc, item) || CanSee(npc, item, SightRange));
    }

    private bool IsRaidPeerArmament(EntityUid npc, AutonomousRaidComponent raid, EntityUid item)
    {
        foreach (var member in raid.Members)
        {
            if (member == npc || !IsOperative(member) || !TryComp(member, out AutonomousRaiderComponent? owner))
                continue;

            if (owner.IssuedWeapon == item || owner.IssuedMagazines.Contains(item))
                return true;
        }

        return false;
    }

    internal void ReadyRaidWeapon(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid)
    {
        if (raid.Phase != RaidPhase.Active || npc.Comp.PerformingEva || npc.Comp.Intent == RaidIntent.Captive
            || npc.Comp.ReloadWeapon != null || !CanStartAction(npc))
            return;

        var gun = FindGun(npc);
        if ((gun == null || _guns.GetAmmoCount(gun.Value) == 0 && !HasCompatibleMagazine(npc, gun.Value))
            && npc.Comp.IssuedWeapon is { } ownWeapon
            && IsAccessibleDroppedRaidItem(npc, ownWeapon)
            && TryPickupRaidGroundItem(npc, ownWeapon))
            gun = ownWeapon;

        if (gun is not { } weapon)
            return;

        if (_guns.GetAmmoCount(weapon) <= 3 && !HasCompatibleMagazine(npc, weapon))
        {
            foreach (var magazine in npc.Comp.IssuedMagazines)
            {
                if (!IsAccessibleDroppedRaidItem(npc, magazine) || !IsMagazineFor(magazine, weapon)
                    || !TryPickupRaidGroundItem(npc, magazine, weapon))
                    continue;

                TryCarrySpare(npc, magazine);
                ReadInventory(npc);
                break;
            }
        }

        if (npc.Comp.Intent is (RaidIntent.Hold or RaidIntent.Move or RaidIntent.Fight)
            && _hands.GetActiveItem(npc.Owner) != weapon
            && !(npc.Comp.DoorBreakTarget != null && _time.CurTime < npc.Comp.DoorBreakTouch + DoorWorkTimeout))
            TryPrepareCombatHand(npc, weapon);
    }

    private void ScoreDroppedIssuedWeapon(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, ref RaidOrder order)
    {
        if (raid.Phase != RaidPhase.Active || npc.Comp.PerformingEva)
            return;

        var gun = FindGun(npc);
        var onShuttle = Transform(npc).GridUid == raid.Shuttle;
        if ((gun == null || _guns.GetAmmoCount(gun.Value) == 0 && !HasCompatibleMagazine(npc, gun.Value))
            && npc.Comp.IssuedWeapon is { } weapon
            && IsAccessibleDroppedRaidItem(npc, weapon)
            && (npc.Comp.FailedTarget != weapon || _time.CurTime >= npc.Comp.RetryTargetAfter))
        {
            var usable = _guns.GetAmmoCount(weapon) > 0 || HasCompatibleMagazine(npc, weapon);
            var score = (onShuttle ? 110f : 96f) - (usable ? 0f : 18f);
            Consider(ref order, new RaidOrder(RaidIntent.Loot, score, Transform(weapon).Coordinates, weapon));
            return;
        }

        if (gun is not { } ownGun || _guns.GetAmmoCount(ownGun) > 3 || HasCompatibleMagazine(npc, ownGun))
            return;

        foreach (var magazine in npc.Comp.IssuedMagazines)
        {
            if (!IsAccessibleDroppedRaidItem(npc, magazine) || !IsMagazineFor(magazine, ownGun)
                || npc.Comp.FailedTarget == magazine && _time.CurTime < npc.Comp.RetryTargetAfter)
                continue;

            Consider(ref order, new RaidOrder(RaidIntent.Loot, onShuttle ? 101f : 88f, Transform(magazine).Coordinates, magazine));
        }
    }
}
