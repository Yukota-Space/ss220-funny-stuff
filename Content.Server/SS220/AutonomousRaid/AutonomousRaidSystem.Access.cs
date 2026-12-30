// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Server.Access.Systems;
using Content.Shared.Access.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Doors.Components;
using Content.Shared.SS220.AutonomousRaid;
using Robust.Shared.Map;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private IdCardConsoleSystem _raidIdConsole = default!;

    private bool CanPresentRaidAccessCard(Entity<AutonomousRaiderComponent> npc, EntityUid door)
    {
        if (!HasComp<AccessReaderComponent>(door))
            return false;

        foreach (var card in npc.Comp.Inventory)
        {
            if (IsRaidCredential(card) && IsPersonalItem(npc, card) && _access.IsAllowed(card, door))
                return true;
        }

        return false;
    }

    private bool TryPresentRaidAccessCard(Entity<AutonomousRaiderComponent> npc, EntityUid door)
    {
        if (!CanStartAction(npc) || !_interaction.InRangeUnobstructed(npc.Owner, door))
            return false;

        foreach (var card in npc.Comp.Inventory)
        {
            if (!IsRaidCredential(card) || !IsPersonalItem(npc, card) || !_access.IsAllowed(card, door)
                || !TryPrepareHand(npc, card))
                continue;

            if (_access.IsAllowed(npc.Owner, door))
                return true;
        }

        return false;
    }

    private int CountRaidAccessBenefit(Entity<AutonomousRaiderComponent> npc, EntityUid card, EntityUid? previousCredential = null)
    {
        if (!IsRaidCredential(card))
            return 0;

        var benefit = 0;
        foreach (var (door, _) in npc.Comp.KnownDoors)
        {
            if (TerminatingOrDeleted(door) || !HasComp<DoorComponent>(door) || !HasComp<AccessReaderComponent>(door)
                || _access.IsAllowed(previousCredential ?? npc.Owner, door) || !_access.IsAllowed(card, door))
                continue;

            benefit++;
        }

        return benefit;
    }

    private bool RaidNeedsMoreAccess(Entity<AutonomousRaiderComponent> npc)
    {
        foreach (var (door, _) in npc.Comp.KnownDoors)
        {
            if (TerminatingOrDeleted(door) || !HasComp<DoorComponent>(door) || !HasComp<AccessReaderComponent>(door)
                || _access.IsAllowed(npc.Owner, door) || CanPresentRaidAccessCard(npc, door))
                continue;

            return true;
        }

        return false;
    }

    private bool TryReadRaidIdSlots(EntityUid console, out ItemSlot privileged, out ItemSlot target)
    {
        privileged = default!;
        target = default!;
        if (!_slots.TryGetSlot(console, IdCardConsoleComponent.PrivilegedIdCardSlotId, out var donorSlot)
            || !_slots.TryGetSlot(console, IdCardConsoleComponent.TargetIdCardSlotId, out var targetSlot))
            return false;

        privileged = donorSlot;
        target = targetSlot;
        return true;
    }

    private bool IsRaidAccessCardAvailable(Entity<AutonomousRaiderComponent> npc, EntityUid card)
    {
        return !TerminatingOrDeleted(card) && HasComp<IdCardComponent>(card) && HasComp<AccessComponent>(card)
            && (IsPersonalItem(npc, card) || !_containers.IsEntityInContainer(card) && CanSee(npc, card, SightRange));
    }

    private bool RaidConsoleClaimed(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, EntityUid console,
        TimeSpan now)
    {
        foreach (var member in raid.Members)
        {
            if (member == npc.Owner || !_mobState.IsAlive(member) || !TryComp(member, out AutonomousRaiderComponent? other))
                continue;

            if (other.AccessConsole == console && now < other.AccessPlanUntil)
                return true;
        }

        return false;
    }

    private void ScoreRaidAccess(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TransformComponent xform,
        TimeSpan now, ref RaidOrder order)
    {
        var state = npc.Comp;
        if (state.AccessTargetCard != null && now >= state.AccessPlanUntil)
        {
            if (!state.AccessCleaningUp && (state.AccessInsertedTarget || state.AccessInsertedDonor))
            {
                state.AccessCleaningUp = true;
                state.AccessPlanUntil = now + TimeSpan.FromSeconds(10);
            }
            else
                FinishRaidAccessPlan(state, now, false);
        }

        if (raid.Phase != RaidPhase.Active || state.Hostile != null || state.NeedsAir || state.RecoveringFromFall
            || state.Surrendered || order.Score >= 72f || xform.GridUid != raid.StationGrid)
            return;

        if (state.AccessTargetCard != null)
        {
            if (TryGetRaidAccessOrder(npc, now, out var pending))
                Consider(ref order, pending);
            else
                FinishRaidAccessPlan(state, now, false);
            return;
        }

        if (now < state.NextAccessSearch || now < state.AccessRetryAfter)
            return;

        state.NextAccessSearch = now + TimeSpan.FromSeconds(4);
        if (!RaidNeedsMoreAccess(npc))
            return;

        var cards = new List<EntityUid>(10);
        foreach (var item in state.Inventory)
        {
            if (cards.Count >= 10)
                break;
            if (IsRaidAccessCardAvailable(npc, item) && !cards.Contains(item))
                cards.Add(item);
        }

        foreach (var item in state.Nearby)
        {
            if (cards.Count >= 10)
                break;
            if (IsRaidAccessCardAvailable(npc, item) && !cards.Contains(item))
                cards.Add(item);
        }

        EntityUid? chosenConsole = null;
        EntityUid? chosenTarget = null;
        EntityUid? chosenDonor = null;
        var best = float.NegativeInfinity;
        foreach (var console in state.Nearby)
        {
            if (!HasComp<IdCardConsoleComponent>(console) || !CanSee(npc, console, SightRange)
                || !_raidIdConsole.IsRaidIdConsoleAvailable(console) || RaidConsoleClaimed(npc, raid, console, now)
                || !TryReadRaidIdSlots(console, out var privileged, out var targetSlot)
                || targetSlot.Item != null || !xform.Coordinates.TryDistance(EntityManager, Transform(console).Coordinates, out var distance))
                continue;

            foreach (var target in cards)
            {
                if (privileged.Item is { } insertedDonor)
                    ScoreRaidAccessPair(npc, console, target, insertedDonor, distance, true, ref best,
                        ref chosenConsole, ref chosenTarget, ref chosenDonor);
                else
                {
                    foreach (var donor in cards)
                    {
                        ScoreRaidAccessPair(npc, console, target, donor, distance, false, ref best,
                            ref chosenConsole, ref chosenTarget, ref chosenDonor);
                    }
                }
            }
        }

        if (chosenConsole is { } selected && chosenTarget is { } writeCard && chosenDonor is { } grantCard)
        {
            state.AccessConsole = selected;
            state.AccessConsolePosition = Transform(selected).Coordinates;
            state.AccessTargetCard = writeCard;
            state.AccessTargetPosition = Transform(writeCard).Coordinates;
            state.AccessDonorCard = grantCard;
            state.AccessDonorPosition = Transform(grantCard).Coordinates;
            state.AccessPlanUntil = now + TimeSpan.FromSeconds(32);
            if (TryGetRaidAccessOrder(npc, now, out var accessOrder))
            {
                Consider(ref order, accessOrder);
                return;
            }

            FinishRaidAccessPlan(state, now, false);
        }

        var directScore = 0;
        EntityUid? direct = null;
        foreach (var card in cards)
        {
            var benefit = CountRaidAccessBenefit(npc, card);
            if (benefit <= directScore)
                continue;

            direct = card;
            directScore = benefit;
        }

        if (direct is { } pickup && !IsPersonalItem(npc, pickup))
        {
            state.AccessTargetCard = pickup;
            state.AccessTargetPosition = Transform(pickup).Coordinates;
            state.AccessDirectPickup = true;
            state.AccessPlanUntil = now + TimeSpan.FromSeconds(16);
            Consider(ref order, new RaidOrder(RaidIntent.Use, 58f + Math.Min(8, directScore), state.AccessTargetPosition, pickup, pickup));
        }
    }

    private void ScoreRaidAccessPair(Entity<AutonomousRaiderComponent> npc, EntityUid console, EntityUid target, EntityUid donor,
        float distance, bool inserted, ref float best, ref EntityUid? chosenConsole, ref EntityUid? chosenTarget,
        ref EntityUid? chosenDonor)
    {
        if (target == donor || TerminatingOrDeleted(donor) || !inserted && !IsRaidAccessCardAvailable(npc, donor))
            return;

        var benefit = CountRaidAccessBenefit(npc, donor);
        if (benefit <= 0)
            return;

        var gain = _raidIdConsole.GetRaidAccessGain(console, target, donor);
        if (gain <= 0)
            return;

        var score = benefit * 5f + Math.Min(15f, gain) - distance * .25f + (inserted ? 3f : 0f)
            + (IsPersonalItem(npc, target) ? 2f : 0f);
        if (score <= best)
            return;

        best = score;
        chosenConsole = console;
        chosenTarget = target;
        chosenDonor = donor;
    }

    private bool TryGetRaidAccessOrder(Entity<AutonomousRaiderComponent> npc, TimeSpan now, out RaidOrder order)
    {
        order = default;
        var state = npc.Comp;
        if (state.AccessTargetCard is not { } target || TerminatingOrDeleted(target) || now >= state.AccessPlanUntil)
            return false;

        if (state.AccessDirectPickup)
        {
            if (state.AccessTargetPosition is not { } point)
                return false;
            order = new RaidOrder(RaidIntent.Use, 59, point, target, target);
            return true;
        }

        if (state.AccessConsole is not { } console || TerminatingOrDeleted(console)
            || state.AccessConsolePosition is not { } consolePosition || !TryReadRaidIdSlots(console, out var privileged, out var slot))
            return false;

        if (state.AccessCleaningUp)
        {
            order = new RaidOrder(RaidIntent.Use, 66, consolePosition, console, console);
            return true;
        }

        if (state.AccessDonorCard is not { } donor || TerminatingOrDeleted(donor))
            return false;

        if (slot.Item != target && !IsPersonalItem(npc, target))
        {
            if (state.AccessTargetPosition is not { } targetPosition || _containers.IsEntityInContainer(target))
                return false;
            if (CanSee(npc, target, SightRange))
                state.AccessTargetPosition = targetPosition = Transform(target).Coordinates;
            order = new RaidOrder(RaidIntent.Use, 60, targetPosition, target, console);
            return true;
        }

        if (privileged.Item != donor && !IsPersonalItem(npc, donor))
        {
            if (state.AccessDonorPosition is not { } donorPosition || _containers.IsEntityInContainer(donor))
                return false;

            if (CanSee(npc, donor, SightRange))
                state.AccessDonorPosition = donorPosition = Transform(donor).Coordinates;
            order = new RaidOrder(RaidIntent.Use, 60, donorPosition, donor, console);
            return true;
        }

        order = new RaidOrder(RaidIntent.Use, 64, consolePosition, console, console);
        return true;
    }

    private bool TryRunRaidAccessAction(Entity<AutonomousRaiderComponent> npc, Entity<AutonomousRaidComponent> raid,
        EntityUid target, EntityUid? tool)
    {
        var state = npc.Comp;
        var now = _time.CurTime;
        if (state.AccessTargetCard is not { } writeCard || tool == null || tool != (state.AccessConsole ?? writeCard))
            return false;

        if (raid.Comp.Phase != RaidPhase.Active || state.Hostile != null || state.NeedsAir || !CanStartAction(npc)
            || !_interaction.InRangeUnobstructed(npc.Owner, target))
            return true;

        if (state.AccessDirectPickup && target == writeCard)
        {
            var obtained = TryPrepareHand(npc, writeCard) && IsPersonalItem(npc, writeCard);
            if (obtained)
            {
                WearRaidAccessCard(npc, writeCard);
                OnRaidAccessCardObtained(npc, writeCard);
            }
            FinishRaidAccessPlan(state, now, obtained);
            return true;
        }

        if (state.AccessConsole is not { } console || state.AccessDonorCard is not { } donor
            || TerminatingOrDeleted(console))
        {
            FinishRaidAccessPlan(state, now, false);
            return true;
        }

        if (target != console)
        {
            if (target != writeCard && target != donor)
                return false;

            if (TryPrepareHand(npc, target) && IsPersonalItem(npc, target))
            {
                TryStow(npc, target);
                ReadInventory(npc);
                state.NextDecision = now;
            }
            return true;
        }

        if (!TryReadRaidIdSlots(console, out var privileged, out var slot))
        {
            FinishRaidAccessPlan(state, now, false);
            return true;
        }

        if (state.AccessCleaningUp)
        {
            FinishRaidConsoleInteraction(npc, console, writeCard, donor, privileged, slot, now);
            return true;
        }

        if (!_raidIdConsole.IsRaidIdConsoleAvailable(console)
            || slot.Item != null && slot.Item != writeCard || privileged.Item != null && privileged.Item != donor)
        {
            state.AccessCleaningUp = true;
            return true;
        }

        if (slot.Item == null)
        {
            if (IsPersonalItem(npc, writeCard) && TryPrepareHand(npc, writeCard)
                && _slots.TryInsertFromHand(console, slot, npc.Owner) && slot.Item == writeCard)
                state.AccessInsertedTarget = true;
            return true;
        }

        if (privileged.Item == null)
        {
            if (IsPersonalItem(npc, donor) && TryPrepareHand(npc, donor)
                && _slots.TryInsertFromHand(console, privileged, npc.Owner) && privileged.Item == donor)
                state.AccessInsertedDonor = true;
            return true;
        }

        state.AccessProgrammed = _raidIdConsole.TryExtendRaidTargetAccess(console, npc.Owner, writeCard, donor);
        state.AccessCleaningUp = true;
        return true;
    }

    private void FinishRaidConsoleInteraction(Entity<AutonomousRaiderComponent> npc, EntityUid console, EntityUid target,
        EntityUid donor, ItemSlot privileged, ItemSlot slot, TimeSpan now)
    {
        var state = npc.Comp;
        if (state.AccessInsertedTarget && slot.Item == target)
        {
            if (!_slots.TryEjectToHands(console, slot, npc.Owner))
                return;
            state.AccessInsertedTarget = false;
            return;
        }

        if (state.AccessInsertedDonor && privileged.Item == donor)
        {
            if (!_slots.TryEjectToHands(console, privileged, npc.Owner))
                return;
            state.AccessInsertedDonor = false;
            if (IsPersonalItem(npc, donor))
                TryStow(npc, donor);
            return;
        }

        if (state.AccessProgrammed && !IsPersonalItem(npc, target) && !_containers.IsEntityInContainer(target)
            && _interaction.InRangeUnobstructed(npc.Owner, target))
            TryPrepareHand(npc, target);

        if (state.AccessProgrammed && IsPersonalItem(npc, target))
        {
            WearRaidAccessCard(npc, target);
            OnRaidAccessCardObtained(npc, target);
        }

        FinishRaidAccessPlan(state, now, state.AccessProgrammed && IsPersonalItem(npc, target));
    }

    private void WearRaidAccessCard(Entity<AutonomousRaiderComponent> npc, EntityUid card)
    {
        if (!IsPersonalItem(npc, card))
            return;

        if (!_inventory.TryGetSlotEntity(npc, "id", out var current))
        {
            if (TryPrepareHand(npc, card) && _inventory.TryEquip(npc, card, "id", force: false))
            {
                ReadInventory(npc);
                return;
            }
        }
        else if (current == card)
            return;

        TryStow(npc, card);
        ReadInventory(npc);
    }

    private void OnRaidAccessCardObtained(Entity<AutonomousRaiderComponent> npc, EntityUid card)
    {
        var state = npc.Comp;
        state.AccessImprovements++;
        ReadInventory(npc);

        foreach (var (door, _) in state.KnownDoors)
        {
            if (TerminatingOrDeleted(door) || !HasComp<AccessReaderComponent>(door) || !_access.IsAllowed(card, door))
                continue;

            state.DoorCooldowns.Remove(door);
            state.DoorAttempts.Remove(door);
        }

        state.NextDoorSurvey = _time.CurTime;
        state.NextDecision = _time.CurTime;
    }

    private static void FinishRaidAccessPlan(AutonomousRaiderComponent state, TimeSpan now, bool success)
    {
        state.AccessRetryAfter = now + TimeSpan.FromSeconds(success ? 30 : 14);
        state.AccessConsole = null;
        state.AccessTargetCard = null;
        state.AccessDonorCard = null;
        state.AccessTargetPosition = null;
        state.AccessDonorPosition = null;
        state.AccessConsolePosition = null;
        state.AccessDirectPickup = false;
        state.AccessInsertedTarget = false;
        state.AccessInsertedDonor = false;
        state.AccessCleaningUp = false;
        state.AccessProgrammed = false;
        state.AccessPlanUntil = TimeSpan.Zero;
        state.NextDecision = now;
    }
}
