// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Server.Shuttles.Components;
using Content.Shared.Buckle;
using Content.Shared.Buckle.Components;
using Content.Shared.Interaction;
using Content.Shared.Shuttles.Components;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private SharedBuckleSystem _flightBuckle = default!;

    private static readonly TimeSpan SeatPlanInterval = TimeSpan.FromSeconds(.75);
    private static readonly TimeSpan SeatApproachTimeout = TimeSpan.FromSeconds(9);
    private static readonly TimeSpan SeatDepartureGrace = TimeSpan.FromSeconds(20);

    private static bool PreparingSeats(AutonomousRaidComponent raid)
    {
        return (raid.Phase is RaidPhase.Briefing or RaidPhase.Extracting) && !WaitingForBloodlineRescue(raid);
    }

    private bool FlightInProgress(AutonomousRaidComponent raid)
    {
        return HasComp<FTLComponent>(raid.Shuttle) || raid.Phase == RaidPhase.Inbound
            || raid.Phase == RaidPhase.Outbound && !raid.ArrivedHome;
    }

    private bool SuitableFlightSeat(AutonomousRaidComponent raid, EntityUid seat, out StrapComponent strap)
    {
        strap = default!;
        if (TerminatingOrDeleted(seat) || !TryComp(seat, out StrapComponent? component)
            || !component.Enabled || component.Position == StrapPosition.Down)
            return false;

        var transform = Transform(seat);
        if (!transform.Anchored || transform.GridUid != raid.Shuttle)
            return false;

        strap = component;
        return true;
    }

    private bool FlightSeatAvailable(AutonomousRaidComponent raid, EntityUid seat, EntityUid member,
        BuckleComponent buckle, out StrapComponent strap)
    {
        if (!SuitableFlightSeat(raid, seat, out strap) || strap.Size < buckle.Size)
            return false;

        foreach (var occupant in strap.BuckledEntities)
        {
            if (occupant != member)
                return false;
        }

        return true;
    }

    private bool CanPilotFromSeat(AutonomousRaidComponent raid, EntityUid seat)
    {
        return !TerminatingOrDeleted(raid.Console) && _interaction.InRangeUnobstructed(
            _transform.GetMapCoordinates(seat), raid.Console, SharedInteractionSystem.InteractionRange);
    }

    private bool SafeFlightGround(AutonomousRaidComponent raid, EntityCoordinates coordinates)
    {
        return _transform.GetGrid(coordinates) == raid.Shuttle
            && TryComp(raid.Shuttle, out MapGridComponent? grid)
            && _map.TryGetTileRef(raid.Shuttle, grid, coordinates, out var tile)
            && !tile.Tile.IsEmpty && !_turfs.IsSpace(tile);
    }

    private void UpdateFlightSeating(AutonomousRaidComponent raid, TimeSpan now)
    {
        if (FlightInProgress(raid))
            return;

        if (!PreparingSeats(raid) || TerminatingOrDeleted(raid.Shuttle))
        {
            ReleaseFlightSeating(raid, now);
            return;
        }

        if (raid.FlightSeatPlanActive && now < raid.NextFlightSeatPlan)
            return;

        raid.FlightSeatPlanActive = true;
        raid.NextFlightSeatPlan = now + SeatPlanInterval;
        var seats = new List<EntityUid>();
        var reservations = new HashSet<EntityUid>();
        var children = Transform(raid.Shuttle).ChildEnumerator;
        while (children.MoveNext(out var seat))
        {
            if (SuitableFlightSeat(raid, seat, out _))
                seats.Add(seat);
        }

        raid.FlightSeatCapacity = seats.Count;
        raid.FlightSeated = 0;
        raid.FlightSeatsReserved = 0;
        foreach (var member in raid.Members)
        {
            if (!TryComp(member, out AutonomousRaiderComponent? state))
                continue;

            if (!IsOperative(member) || Transform(member).GridUid != raid.Shuttle
                || !TryComp(member, out BuckleComponent? buckle))
            {
                state.FlightSeat = null;
                state.FlightSeatExamined = false;
                continue;
            }

            state.FlightSeatExamined = true;
            if (buckle.BuckledTo is { } occupied && SuitableFlightSeat(raid, occupied, out _))
            {
                state.FlightSeat = occupied;
                state.FlightSecuredSeat = occupied;
                reservations.Add(occupied);
                raid.FlightSeated++;
                continue;
            }

            state.FlightSecuredSeat = null;
            if (state.FlightSeat is not { } reserved)
                continue;

            if (!FlightSeatAvailable(raid, reserved, member, buckle, out _)
                || member == raid.Pilot && !CanPilotFromSeat(raid, reserved)
                || !reservations.Add(reserved))
            {
                state.FlightSeat = null;
                continue;
            }

            if (Transform(member).Coordinates.TryDistance(EntityManager, Transform(reserved).Coordinates, out var distance)
                && distance + .35f < state.FlightSeatDistance)
            {
                state.FlightSeatDistance = distance;
                state.FlightSeatProgressAt = now;
            }

            if (now < state.FlightSeatProgressAt + SeatApproachTimeout)
                continue;

            reservations.Remove(reserved);
            RejectFlightSeat(state, reserved, now);
        }

        if (raid.Pilot is { } pilot)
            AssignFlightSeat(raid, pilot, seats, reservations, now);

        foreach (var member in raid.Members)
        {
            if (member != raid.Pilot)
                AssignFlightSeat(raid, member, seats, reservations, now);
        }

        raid.FlightSeatsReserved = reservations.Count;
        var mayDepart = raid.Phase == RaidPhase.Briefing
            ? now >= raid.PhaseUntil && AllEvacuated(raid)
            : now >= raid.PhaseUntil || AllEvacuated(raid);
        if (mayDepart)
            raid.FlightSeatDeadline ??= now + SeatDepartureGrace;
        else
            raid.FlightSeatDeadline = null;
    }

    private void AssignFlightSeat(AutonomousRaidComponent raid, EntityUid member, List<EntityUid> seats,
        HashSet<EntityUid> reservations, TimeSpan now)
    {
        if (!IsOperative(member) || !TryComp(member, out AutonomousRaiderComponent? state)
            || !TryComp(member, out BuckleComponent? buckle) || buckle.Buckled
            || Transform(member).GridUid != raid.Shuttle || state.FlightSeat != null || state.NeedsAir
            || raid.FlightSeatDeadline is { } deadline && now >= deadline)
            return;

        EntityUid? selected = null;
        var best = float.PositiveInfinity;
        var selectedDistance = float.PositiveInfinity;
        foreach (var seat in seats)
        {
            if (reservations.Contains(seat)
                || state.FlightSeatRetryUntil.TryGetValue(seat, out var retry) && now < retry
                || !FlightSeatAvailable(raid, seat, member, buckle, out var strap)
                || member == raid.Pilot && !CanPilotFromSeat(raid, seat)
                || !Transform(member).Coordinates.TryDistance(EntityManager, Transform(seat).Coordinates, out var distance))
                continue;

            var score = distance + (strap.HasSeatbelt ? 0f : 5f);
            if (score >= best)
                continue;

            selected = seat;
            selectedDistance = distance;
            best = score;
        }

        if (selected is not { } selectedSeat)
            return;

        state.FlightSeat = selectedSeat;
        state.FlightSeatDistance = selectedDistance;
        state.FlightSeatProgressAt = now;
        reservations.Add(selectedSeat);
    }

    private static void RejectFlightSeat(AutonomousRaiderComponent state, EntityUid seat, TimeSpan now)
    {
        state.FlightSeatRetryUntil[seat] = now + SeatApproachTimeout;
        state.FlightSeat = null;
    }

    private bool FlightSeatingReady(AutonomousRaidComponent raid, TimeSpan now)
    {
        if (!raid.FlightSeatPlanActive || raid.FlightSeatDeadline is not { } deadline)
            return false;

        foreach (var member in raid.Members)
        {
            if (!IsOperative(member) || Transform(member).GridUid != raid.Shuttle
                || !TryComp(member, out AutonomousRaiderComponent? state))
                continue;

            if (TryComp(member, out BuckleComponent? buckle) && buckle.BuckledTo is { } seat
                && SuitableFlightSeat(raid, seat, out _))
                continue;

            if (!SafeFlightGround(raid, Transform(member).Coordinates)
                || now < deadline && (!state.FlightSeatExamined || state.FlightSeat != null))
                return false;
        }

        return true;
    }

    private void ReleaseFlightSeating(AutonomousRaidComponent raid, TimeSpan now)
    {
        raid.FlightSeatPlanActive = false;
        raid.FlightSeatDeadline = null;
        raid.FlightSeatsReserved = 0;
        raid.FlightSeated = 0;
        foreach (var member in raid.Members)
        {
            if (!TryComp(member, out AutonomousRaiderComponent? state))
                continue;

            state.FlightSeat = null;
            state.FlightSeatExamined = false;
            state.FlightSeatRetryUntil.Clear();
            if (state.FlightSecuredSeat is not { } seat)
                continue;

            if (!TryComp(member, out BuckleComponent? buckle) || buckle.BuckledTo != seat)
            {
                state.FlightSecuredSeat = null;
                continue;
            }

            if (!IsOperative(member) || now < state.NextFlightBuckleAttempt)
                continue;

            state.NextFlightBuckleAttempt = now + TimeSpan.FromSeconds(.5);
            if (_flightBuckle.TryUnbuckle(member, member, buckle, popup: false))
                state.FlightSecuredSeat = null;
        }
    }

    private bool TryGetFlightOrder(Entity<AutonomousRaiderComponent> npc, TransformComponent xform,
        AutonomousRaidComponent raid, TimeSpan now, out RaidOrder order)
    {
        order = new RaidOrder(RaidIntent.Hold, 0f);
        if (FlightInProgress(raid))
            return true;

        var state = npc.Comp;
        if (!PreparingSeats(raid))
        {
            if (state.FlightSecuredSeat != null)
            {
                ReleaseFlightSeating(raid, now);
                return state.FlightSecuredSeat != null;
            }
            return false;
        }

        if (state.CasualtyPatient != null && raid.Phase == RaidPhase.Extracting)
            return false;

        if (xform.GridUid != raid.Shuttle || !TryComp(npc, out BuckleComponent? buckle))
            return false;

        if (buckle.BuckledTo is { } occupied && SuitableFlightSeat(raid, occupied, out _))
        {
            state.FlightSecuredSeat = occupied;
            state.FlightSeat = occupied;
            if (state.NeedsAir && now >= state.NextFlightBuckleAttempt)
            {
                state.NextFlightBuckleAttempt = now + TimeSpan.FromSeconds(.5);
                if (_flightBuckle.TryUnbuckle(npc.Owner, npc.Owner, buckle, popup: false))
                {
                    state.FlightSecuredSeat = null;
                    RejectFlightSeat(state, occupied, now);
                    return false;
                }
            }

            if (npc.Owner == raid.Pilot)
            {
                if (!CanPilotFromSeat(raid, occupied))
                {
                    if (now >= state.NextFlightBuckleAttempt)
                    {
                        state.NextFlightBuckleAttempt = now + TimeSpan.FromSeconds(.5);
                        if (_flightBuckle.TryUnbuckle(npc.Owner, npc.Owner, buckle, popup: false))
                        {
                            state.FlightSecuredSeat = null;
                            RejectFlightSeat(state, occupied, now);
                        }
                    }
                    return true;
                }

                if (CommandsHelm(npc, raid, now))
                    order = new RaidOrder(RaidIntent.Pilot, 88, Transform(raid.Console).Coordinates, raid.Console);
            }
            return true;
        }

        if (state.RecoveringFromFall || !_blocker.CanMove(npc) || state.NeedsAir || !CanStartAction(npc))
            return false;

        if (CommandsHelm(npc, raid, now))
        {
            state.FlightSeat = null;
            order = new RaidOrder(RaidIntent.Pilot, 88, Transform(raid.Console).Coordinates, raid.Console);
            return true;
        }

        if (state.FlightSeat is { } reserved && FlightSeatAvailable(raid, reserved, npc.Owner, buckle, out _)
            && (raid.FlightSeatDeadline is not { } deadline || now < deadline))
        {
            if (now >= state.NextFlightBuckleAttempt
                && _interaction.InRangeUnobstructed(npc.Owner, reserved, buckle.Range))
            {
                StopMoving(npc);
                state.NextFlightBuckleAttempt = now + TimeSpan.FromSeconds(.5);
                if (_flightBuckle.TryBuckle(npc.Owner, npc.Owner, reserved, buckle, popup: false))
                    state.FlightSecuredSeat = reserved;
                else
                    RejectFlightSeat(state, reserved, now);
                return true;
            }

            order = new RaidOrder(RaidIntent.Move, 110, Transform(reserved).Coordinates, reserved);
            return true;
        }

        if (state.FlightSeat is { } unavailable)
            RejectFlightSeat(state, unavailable, now);

        if (SafeFlightGround(raid, state.StagingPosition)
            && xform.Coordinates.TryDistance(EntityManager, state.StagingPosition, out var distance) && distance > .8f)
            order = new RaidOrder(RaidIntent.Move, 110, state.StagingPosition);

        return true;
    }

    private bool TryRunFlightSeatMove(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid)
    {
        if (!PreparingSeats(raid) || npc.Comp.FlightSeat is not { } target || npc.Comp.Target != target
            || !TryComp(npc, out BuckleComponent? buckle))
            return false;

        if (buckle.Buckled || !FlightSeatAvailable(raid, target, npc.Owner, buckle, out _))
        {
            StopMoving(npc);
            return true;
        }

        TryMoveTo(npc, raid, Transform(target).Coordinates, .35f, target, buckle.Range);
        return true;
    }
}
