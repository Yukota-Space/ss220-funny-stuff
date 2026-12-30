// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Armor;
using Content.Shared.Clothing.Components;
using Content.Shared.Inventory;
using Content.Shared.Repairable;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.Tools.Components;
using Robust.Shared.Prototypes;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private static readonly (string Name, SlotFlags Flag)[] ProtectiveEquipmentSlots =
        [("outerClothing", SlotFlags.OUTERCLOTHING), ("head", SlotFlags.HEAD), ("mask", SlotFlags.MASK)];
    private static readonly ProtoId<Content.Shared.Damage.Prototypes.DamageTypePrototype> Piercing = "Piercing";
    private static readonly ProtoId<Content.Shared.Damage.Prototypes.DamageTypePrototype> Slash = "Slash";
    private static readonly ProtoId<Content.Shared.Damage.Prototypes.DamageTypePrototype> Heat = "Heat";

    private string? FindClothingUpgrade(EntityUid uid, EntityUid item)
    {
        if (!TryComp(item, out ClothingComponent? clothing) || !CanLootClothing(item))
            return null;

        var value = ArmorValue(item);
        foreach (var (slot, flag) in ProtectiveEquipmentSlots)
        {
            if ((clothing.Slots & flag) == 0)
                continue;

            if (!_inventory.TryGetSlotEntity(uid, slot, out var current))
                return slot;

            if (HasComp<Content.Server.Atmos.Components.PressureProtectionComponent>(current)
                && !HasComp<Content.Server.Atmos.Components.PressureProtectionComponent>(item))
                continue;

            if (value > ArmorValue(current.Value) + .27f)
                return slot;
        }

        return null;
    }

    private float ArmorValue(EntityUid item)
    {
        var pressure = HasComp<Content.Server.Atmos.Components.PressureProtectionComponent>(item) ? 2f : 0f;
        if (!TryComp(item, out ArmorComponent? armor))
            return pressure;

        return pressure + 3f - armor.Modifiers.Coefficients.GetValueOrDefault(Piercing, 1f)
            - armor.Modifiers.Coefficients.GetValueOrDefault(Slash, 1f)
            - armor.Modifiers.Coefficients.GetValueOrDefault(Heat, 1f);
    }

    private bool CanLootClothing(EntityUid item)
    {
        return HasComp<ClothingComponent>(item) && (HasComp<ArmorComponent>(item)
            || HasComp<Content.Server.Atmos.Components.PressureProtectionComponent>(item));
    }

    private bool TryUpgradeClothing(Entity<AutonomousRaiderComponent> npc, EntityUid item)
    {
        if (npc.Comp.NeedsAir || !TryComp(item, out ClothingComponent? clothing)
            || FindClothingUpgrade(npc, item) is not { } slot
            || !_inventory.CanEquip(npc, item, slot, out _, clothing: clothing))
            return false;

        EntityUid? old = null;
        if (_inventory.TryGetSlotEntity(npc, slot, out var previous))
        {
            if (!_inventory.TryUnequip(npc, slot, out old))
                return false;
        }

        if (_inventory.TryEquip(npc, item, slot, checkDoafter: true))
        {
            if (old is { } dropped && _hands.TrySelect(npc, dropped))
                TryStow(npc, dropped);
            PrepareSuit(npc);
            return true;
        }

        if (old is { } restore)
            _inventory.TryEquip(npc, restore, slot);

        return false;
    }

    private void ScoreRepairs(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, ref RaidOrder order)
    {
        if (Transform(npc).GridUid != raid.Shuttle || order.Score >= 72f || npc.Comp.Hostile != null)
            return;

        if (raid.Phase != RaidPhase.Briefing && npc.Comp.Role != RaidRole.Engineer
            && raid.Pilot != npc.Owner && npc.Comp.TechnicalSkill < .55f)
            return;

        foreach (var uid in npc.Comp.Nearby)
        {
            if (!TryComp(uid, out RepairableComponent? repair) || Damage(uid) < 7f || !CanSee(npc, uid, SightRange))
                continue;

            foreach (var item in npc.Comp.Inventory)
            {
                if (!IsPersonalItem(npc, item) || !_tools.HasQuality(item, repair.QualityNeeded))
                    continue;

                var score = (uid == raid.Console ? 77f : 54f) + npc.Comp.TechnicalSkill * 5f;
                ConsiderSquadTask(npc, raid, _time.CurTime, ref order, new RaidOrder(RaidIntent.Repair, score, Transform(uid).Coordinates, uid, item));
                break;
            }
        }
    }

    private void RunRepair(Entity<AutonomousRaiderComponent> npc, EntityUid target, EntityUid? tool)
    {
        if (tool is not { } item || !HasComp<RepairableComponent>(target) || Damage(target) <= 0f
            || !TryPrepareHand(npc, item))
            return;

        if (TryComp(item, out WelderComponent? welder) && !welder.Enabled)
        {
            _hands.TryUseItemInHand(npc);
            return;
        }

        _interaction.UserInteraction(npc, Transform(target).Coordinates, target);
        QueueCue(npc.Comp, RaidCue.Assured);
    }
}
