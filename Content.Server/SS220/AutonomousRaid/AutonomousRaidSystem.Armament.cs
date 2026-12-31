// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Linq;
using Content.Shared.Lock;
using Content.Shared.Storage;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Systems;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private static readonly string[] RaidArmamentStorageSlots = ["back", "belt"];

    private RaidArmamentPrototype? SelectRaidArmament(float difficulty)
    {
        RaidArmamentPrototype? selected = null;
        foreach (var option in _prototypes.EnumeratePrototypes<RaidArmamentPrototype>())
        {
            if (option.MinimumDifficulty > difficulty || selected != null && option.MinimumDifficulty <= selected.MinimumDifficulty)
                continue;

            selected = option;
        }
        return selected;
    }

    private bool TryEquipRaidArmament(Entity<AutonomousRaiderComponent> npc, RaidArmamentPrototype armament)
    {
        if (!TrySpawnLoadedRaidWeapon(npc, armament, out var weapon))
            return false;

        if (!TrySecureIssuedWeapon(npc, weapon)
            && !_hands.TryPickupAnyHand(npc, weapon, checkActionBlocker: false, animate: false))
        {
            QueueDel(weapon);
            Log.Warning($"Cannot carry loaded raid weapon {armament.Weapon} on {npc.Owner}.");
            return false;
        }

        var issued = npc.Comp.IssuedMagazines;
        var requested = Math.Clamp(armament.SpareMagazines, 1, 4);
        GiveRaidSpares(npc, weapon, armament, requested, issued);
        ReadInventory(npc);
        var spares = 0;
        foreach (var magazine in issued)
        {
            if (!IsPersonalItem(npc, magazine) || !IsMagazineFor(magazine, weapon))
                continue;

            if (!npc.Comp.Inventory.Contains(magazine))
                npc.Comp.Inventory.Add(magazine);

            spares++;
        }

        if (!IsPersonalItem(npc, weapon) || _guns.GetAmmoCount(weapon) <= 0)
        {
            Log.Warning($"Raid operative {npc.Owner} lost its issued weapon {armament.Weapon} during equipment.");
            return false;
        }

        npc.Comp.IssuedWeapon = weapon;
        if (!npc.Comp.Inventory.Contains(weapon))
            npc.Comp.Inventory.Add(weapon);

        if (spares == 0)
            Log.Warning($"Raid operative {npc.Owner} has no accessible personal spare for {armament.Weapon}; shared stores remain available.");

        Log.Info($"Raid armament: {npc.Owner} {armament.Weapon} loaded={_guns.GetAmmoCount(weapon)} stowed={!_hands.IsHolding(npc.Owner, weapon)} spares={spares}/{requested}.");
        return true;
    }

    private bool TrySpawnLoadedRaidWeapon(EntityUid npc, RaidArmamentPrototype armament, out EntityUid weapon)
    {
        weapon = Spawn(armament.Weapon, Transform(npc).Coordinates);
        if (HasComp<GunComponent>(weapon) && TryLoadIssuedWeapon(weapon, armament))
            return true;

        QueueDel(weapon);
        Log.Warning($"Cannot load issued raid weapon {armament.Weapon} on {npc}.");
        return false;
    }

    private void GiveRaidSpares(EntityUid npc, EntityUid weapon, RaidArmamentPrototype armament, int requested, List<EntityUid>? issued)
    {
        var location = Transform(npc).Coordinates;
        for (var i = 0; i < requested; i++)
        {
            var magazine = Spawn(armament.Magazine, location);
            if (!IsMagazineFor(magazine, weapon) || !TryCarrySpare(npc, magazine))
            {
                QueueDel(magazine);
                break;
            }

            issued?.Add(magazine);
        }
    }

    private bool TrySecureIssuedWeapon(Entity<AutonomousRaiderComponent> npc, EntityUid weapon)
    {
        if (TryEquipRaidPocket(npc, weapon))
            return true;

        foreach (var storageSlot in RaidArmamentStorageSlots)
        {
            if (TryStoreRaidItem(npc, weapon, storageSlot))
                return true;
        }

        return TryMakeRaidWeaponSpace(npc, weapon);
    }

    private bool TryEquipRaidPocket(EntityUid npc, EntityUid item)
    {
        return !_inventory.TryGetSlotEntity(npc, "pocket2", out _)
            && _inventory.TryEquip(npc, item, "pocket2", silent: true)
            && IsPersonalItem(npc, item);
    }

    private bool TryStoreRaidItem(EntityUid npc, EntityUid item, string storageSlot)
    {
        if (!_inventory.TryGetSlotEntity(npc, storageSlot, out var bag)
            || !IsPersonalItem(npc, bag.Value)
            || TryComp(bag, out LockComponent? bagLock) && bagLock.Locked
            || !TryComp(bag, out StorageComponent? storage)
            || !_storage.CanInsert(bag.Value, item, out _, storage))
            return false;

        return _storage.Insert(bag.Value, item, out _, npc, storage) && IsPersonalItem(npc, item);
    }

    private bool TryMakeRaidWeaponSpace(Entity<AutonomousRaiderComponent> npc, EntityUid weapon)
    {
        if (!_inventory.TryGetSlotEntity(npc, "back", out var bag)
            || !TryComp(bag, out StorageComponent? storage)
            || !IsPersonalItem(npc, bag.Value)
            || TryComp(bag, out LockComponent? bagLock) && bagLock.Locked)
            return false;

        foreach (var item in storage.Container.ContainedEntities.ToArray())
        {
            if (item == weapon || HasComp<GunComponent>(item) || !IsPersonalItem(npc, item))
                continue;

            if (!TryEquipRaidPocket(npc, item) && !TryStoreRaidItem(npc, item, "belt"))
                continue;

            if (TryStoreRaidItem(npc, weapon, "back"))
                return true;
        }

        return false;
    }

    private bool TryLoadIssuedWeapon(EntityUid weapon, RaidArmamentPrototype armament)
    {
        if (!_slots.TryGetSlot(weapon, SharedGunSystem.MagazineSlot, out var slot))
            return false;

        if (slot.Item is not { } startingMagazine || _guns.GetAmmoCount(startingMagazine) <= 0)
        {
            var magazine = Spawn(armament.Magazine, Transform(weapon).Coordinates);
            if (!IsMagazineFor(magazine, weapon))
            {
                QueueDel(magazine);
                return false;
            }

            if (slot.HasItem)
            {
                if (!_slots.TryEject(weapon, slot, null, out var empty))
                {
                    QueueDel(magazine);
                    return false;
                }

                QueueDel(empty.Value);
            }

            if (!_slots.TryInsert(weapon, slot, magazine, null))
            {
                QueueDel(magazine);
                return false;
            }
        }

        if (TryComp(weapon, out ChamberMagazineAmmoProviderComponent? chamber) && chamber.BoltClosed is { } closed)
        {
            if (_slots.GetItemOrNull(weapon, SharedGunSystem.ChamberSlot) == null && closed)
                _guns.SetBoltClosed(weapon, chamber, false);

            _guns.SetBoltClosed(weapon, chamber, true);
            return _slots.GetItemOrNull(weapon, SharedGunSystem.ChamberSlot) != null;
        }

        return _guns.GetAmmoCount(weapon) > 0;
    }

    private bool TryCarrySpare(EntityUid npc, EntityUid magazine)
    {
        return TryEquipRaidPocket(npc, magazine)
            || TryStoreRaidItem(npc, magazine, "belt")
            || TryStoreRaidItem(npc, magazine, "back");
    }
}
