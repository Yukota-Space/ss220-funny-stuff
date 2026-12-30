// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Server.Construction.Components;
using Content.Server.Destructible;
using Content.Server.Nuke;
using Content.Server.Power.Components;
using Content.Server.Solar.Components;
using Content.Shared.Clothing.Components;
using Content.Shared.Damage.Components;
using Content.Shared.Doors.Components;
using Content.Shared.FixedPoint;
using Content.Shared.Item;
using Content.Shared.Light.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Tag;
using Content.Shared.Weapons.Melee;
using Content.Shared.Weapons.Melee.Components;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Wieldable.Components;
using Robust.Shared.Prototypes;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private DestructibleSystem _raidDestructible = default!;

    private static readonly ProtoId<TagPrototype> RaidWallTag = "Wall";
    private static readonly ProtoId<TagPrototype> RaidPickaxeTag = "Pickaxe";
    private static readonly ProtoId<TagPrototype> RaidFireAxeTag = "FireAxe";

    private enum RaidStructureKind : byte
    {
        Furnishing,
        Barrier,
        Equipment,
        Power,
    }

    private bool IsBreakableRaidStructure(EntityUid target)
    {
        return !TerminatingOrDeleted(target) && !EntityManager.IsQueuedForDeletion(target)
            && !HasComp<MobStateComponent>(target) && !HasComp<NukeComponent>(target)
            && TryComp(target, out TransformComponent? xform) && xform.Anchored
            && TryComp(target, out DestructibleComponent? destructible) && !destructible.IsBroken
            && HasComp<DamageableComponent>(target) && _raidDestructible.DestroyedAt(target, destructible) != FixedPoint2.MaxValue;
    }

    private RaidStructureKind GetRaidStructureKind(EntityUid target)
    {
        if (HasComp<ApcComponent>(target) || HasComp<PowerNetworkBatteryComponent>(target)
            || HasComp<PowerSupplierComponent>(target) || HasComp<ApcPowerProviderComponent>(target)
            || HasComp<SolarPanelComponent>(target))
            return RaidStructureKind.Power;

        if (HasComp<MachineComponent>(target) || HasComp<ComputerComponent>(target) || HasComp<PoweredLightComponent>(target))
            return RaidStructureKind.Equipment;

        return HasComp<DoorComponent>(target) || _raidWeaponTags.HasTag(target, RaidWallTag)
            ? RaidStructureKind.Barrier : RaidStructureKind.Furnishing;
    }

    private static float ScoreRaidStructure(RaidStructureKind kind, float distance)
    {
        var priority = kind switch
        {
            RaidStructureKind.Power => 78f,
            RaidStructureKind.Equipment => 66f,
            RaidStructureKind.Barrier => 54f,
            _ => 42f,
        };
        return priority - distance * .35f;
    }

    private bool IsRaidStructureTool(EntityUid item)
    {
        return HasComp<ItemComponent>(item) && !HasComp<ClothingComponent>(item) && !HasComp<GunComponent>(item)
            && TryComp(item, out MeleeWeaponComponent? melee) && !melee.MustBeEquippedToUse
            && melee.Damage.GetTotal() > FixedPoint2.Zero
            && (IsRaidMeleeWeapon(item) || _raidWeaponTags.HasTag(item, RaidPickaxeTag)
                || _raidWeaponTags.HasTag(item, RaidFireAxeTag));
    }

    private bool TryGetStructureWeapon(Entity<AutonomousRaiderComponent> npc, out EntityUid weapon,
        out MeleeWeaponComponent melee)
    {
        weapon = default;
        melee = default!;
        EntityUid? skip = null;
        var active = _hands.GetActiveItem(npc.Owner);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            EntityUid? best = null;
            var bestDamage = 0f;
            foreach (var item in npc.Comp.Inventory)
            {
                if (item == skip || !IsRaidStructureTool(item) || !IsPersonalItem(npc, item)
                    || !TryComp(item, out MeleeWeaponComponent? candidate))
                    continue;

                var damage = candidate.Damage.GetTotal().Float() * candidate.ClickDamageModifier.Float() * candidate.AttackRate;
                if (damage > bestDamage || damage > 0 && damage == bestDamage && item == active)
                {
                    bestDamage = damage;
                    best = item;
                }
            }

            if (best is not { } selected)
                return false;

            skip = selected;
            if (!TryPrepareCombatHand(npc, selected))
                continue;

            if (HasComp<MeleeRequiresWieldComponent>(selected)
                && (!TryComp(selected, out WieldableComponent? grip) || !grip.Wielded
                    && (!TryFreeCombatHand(npc, selected) || !_wield.TryWield(selected, grip, npc))))
                continue;

            _combatMode.SetInCombatMode(npc, true);
            if (_melee.TryGetWeapon(npc, out var actual, out var equipped) && actual == selected)
            {
                weapon = actual;
                melee = equipped;
                return true;
            }
        }

        return false;
    }
}
