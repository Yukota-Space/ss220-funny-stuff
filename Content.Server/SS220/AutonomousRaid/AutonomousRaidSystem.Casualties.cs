// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Buckle.Components;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Physics;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.Wieldable.Components;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private const float ContinuingCasualtyRescueScore = 117f;
    private const float CasualtyDropRadius = 1.65f;
    private static readonly TimeSpan CasualtyStall = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CasualtyRetry = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan CasualtyStep = TimeSpan.FromSeconds(.3);

    private bool CanDepartWithoutStrandedCasualties(AutonomousRaidComponent raid, TimeSpan now)
    {
        if (raid.Phase != RaidPhase.Extracting || now < raid.PhaseUntil ||
            raid.CasualtyTransfers.Count > 0 && now < raid.PhaseUntil + SeatDepartureGrace)
            return false;

        foreach (var member in raid.Members)
        {
            if (!TerminatingOrDeleted(member) && TryComp(member, out AutonomousRaiderComponent? state) &&
                !state.Surrendered && Transform(member).GridUid != raid.Shuttle && !_mobState.IsDead(member) &&
                !_mobState.IsCritical(member))
                return false;
        }
        return true;
    }

    private bool CanCarryBetween(AutonomousRaidComponent raid, EntityUid? from, EntityUid? to)
    {
        if (from == null || to == null)
            return false;
        if (from == to)
            return true;

        return (from == raid.StationGrid && to == raid.Shuttle || from == raid.Shuttle && to == raid.StationGrid)
            && raid.RoutePortal >= 0 && raid.ShipAirlock is { } ship && raid.StationAirlock is { } station
            && IsUsableDockPair(ship, station, raid, out var portal) && raid.RoutePortal == portal;
    }

    private bool CasualtyFloorSafe(EntityCoordinates point)
    {
        if (_transform.GetGrid(point) is not { } uid || !TryComp(uid, out MapGridComponent? grid))
            return false;

        var index = _map.TileIndicesFor(uid, grid, point);
        return _map.TryGetTileRef(uid, grid, index, out var tile) && !tile.Tile.IsEmpty && !_turfs.IsSpace(tile)
            && IsOpenRaidFloor(tile) && !_atmosphere.IsHotspotActive(uid, index) && !IsHazardousAir(point);
    }

    private bool IsCasualtyExposed(EntityCoordinates point, EntityUid? threat)
    {
        return threat is { } enemy && !TerminatingOrDeleted(enemy)
            && _interaction.InRangeUnobstructed(_transform.ToMapCoordinates(point), enemy, SightRange, CollisionGroup.Opaque);
    }

    private void ScoreCasualtyRescue(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        Entity<AutonomousRaiderComponent> patient, EntityCoordinates seenAt, bool hasTreatment, EntityUid? threat,
        TimeSpan now, ref RaidOrder order)
    {
        var state = npc.Comp;
        if (state.CasualtyPatient != null || state.NeedsAir || state.PerformingEva || patient.Comp.Surrendered
            || state.CasualtyRetryPatient == patient.Owner && now < state.CasualtyRetryAt
            || raid.Phase is not (RaidPhase.Active or RaidPhase.Extracting)
            || raid.Phase == RaidPhase.Extracting && now >= raid.PhaseUntil
            || _pulling.IsPulling(npc) || _pulling.IsPulled(patient) || _containers.IsEntityInContainer(patient)
            || TryComp(patient, out BuckleComponent? buckle) && buckle.Buckled)
            return;

        var patientGrid = Transform(patient).GridUid;
        var rescuerGrid = Transform(npc).GridUid;
        if (!CanCarryBetween(raid, rescuerGrid, patientGrid)
            || (raid.Pilot == npc.Owner && rescuerGrid == raid.Shuttle))
            return;

        var evac = raid.Phase == RaidPhase.Extracting && patientGrid != raid.Shuttle
            && !WaitingForBloodlineRescue(raid) && CanCarryBetween(raid, patientGrid, raid.Shuttle);
        var safeHere = CasualtyFloorSafe(seenAt) && !IsCasualtyExposed(seenAt, threat);
        if (!evac && safeHere && (hasTreatment || patientGrid == raid.Shuttle ||
            patient.Comp.CasualtyShelter is { } shelter && SameRoutePoint(shelter, seenAt, CasualtyDropRadius)))
            return;

        var score = (evac || !safeHere ? 106f : 88f) + state.MedicalSkill * 5f;
        Consider(ref order, new RaidOrder(RaidIntent.Rescue, score, seenAt, patient));
    }

    private bool TryClaimCasualty(Entity<AutonomousRaiderComponent> npc, EntityUid patient)
    {
        if (!IsOperative(npc) || !TryComp(npc.Comp.Raid, out AutonomousRaidComponent? raid)
            || !TryComp(patient, out AutonomousRaiderComponent? ally) || ally.Raid != npc.Comp.Raid
            || ally.CasualtyRescuer != null || !_mobState.IsCritical(patient)
            || _pulling.IsPulled(patient) || _pulling.IsPulling(npc))
            return false;

        var now = _time.CurTime;
        npc.Comp.CasualtyPatient = patient;
        ally.CasualtyRescuer = npc;
        npc.Comp.CasualtyDeadline = now + TimeSpan.FromSeconds(80);
        npc.Comp.CasualtyProgressBy = now + CasualtyStall;
        npc.Comp.CasualtyBestDistance = float.PositiveInfinity;
        npc.Comp.NextCasualtyStep = now;
        npc.Comp.NextCasualtySafetyCheck = now;
        raid.CasualtyTransfers.Add((npc.Owner, patient));
        return true;
    }

    private void MaintainCasualtyRescues(AutonomousRaidComponent raid, TimeSpan now, bool releaseAll = false)
    {
        for (var i = raid.CasualtyTransfers.Count - 1; i >= 0; i--)
        {
            var (member, patient) = raid.CasualtyTransfers[i];
            if (!TryComp(member, out AutonomousRaiderComponent? state) || state.CasualtyPatient != patient)
            {
                raid.CasualtyTransfers.RemoveAt(i);
                ReleaseCasualtyClaim(member, patient);
                continue;
            }

            if (releaseAll || raid.Phase is not (RaidPhase.Active or RaidPhase.Extracting)
                || raid.Phase == RaidPhase.Extracting && now >= raid.PhaseUntil + SeatDepartureGrace
                || !IsOperative(member) || state.Intent != RaidIntent.Rescue || state.NeedsAir
                || now >= state.CasualtyProgressBy || now >= state.CasualtyDeadline
                || TerminatingOrDeleted(patient) || !_mobState.IsCritical(patient)
                || _containers.IsEntityInContainer(patient) || !TryComp(patient, out AutonomousRaiderComponent? ally)
                || ally.CasualtyRescuer != member || ally.Raid != state.Raid)
                EndCasualtyRescue((member, state), raid);
        }
    }

    private void EndCasualtyRescue(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent? raid = null)
    {
        var state = npc.Comp;
        if (state.CasualtyPatient is not { } patient)
            return;

        state.CasualtyPatient = null;
        state.CasualtyDropoff = null;
        state.CasualtyPullStarted = false;
        state.CasualtyRetryPatient = patient;
        state.CasualtyRetryAt = _time.CurTime + CasualtyRetry;
        state.NextDecision = _time.CurTime;
        if (raid != null || TryComp(state.Raid, out raid))
            raid.CasualtyTransfers.Remove((npc.Owner, patient));

        ReleaseCasualtyClaim(npc.Owner, patient);
        if (state.Intent == RaidIntent.Rescue)
            StopMoving(npc);
    }

    private void ReleaseCasualtyClaim(EntityUid rescuer, EntityUid patient)
    {
        if (TryComp(patient, out AutonomousRaiderComponent? ally) && ally.CasualtyRescuer == rescuer)
            ally.CasualtyRescuer = null;
        if (TryComp(patient, out PullableComponent? pulled) && pulled.Puller == rescuer)
            _pulling.TryStopPull(patient, pulled, rescuer);
    }

    private void RunRescue(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid)
    {
        var state = npc.Comp;
        var now = _time.CurTime;
        if (now < state.NextCasualtyStep || state.CasualtyPatient is not { } patient)
            return;

        state.NextCasualtyStep = now + CasualtyStep;
        if (state.Target != patient || !TryComp(patient, out AutonomousRaiderComponent? ally)
            || ally.CasualtyRescuer != npc.Owner || !_mobState.IsCritical(patient)
            || !TryComp(patient, out PullableComponent? pullable) || !TryComp(npc, out PullerComponent? puller)
            || pullable.Puller is { } owner && owner != npc.Owner || puller.Pulling is { } other && other != patient
            || _containers.IsEntityInContainer(patient) || TryComp(patient, out BuckleComponent? buckle) && buckle.Buckled)
        {
            EndCasualtyRescue(npc, raid);
            return;
        }

        var patientTransform = Transform(patient);
        var rescuer = Transform(npc);
        if (!CanCarryBetween(raid, rescuer.GridUid, patientTransform.GridUid))
        {
            EndCasualtyRescue(npc, raid);
            return;
        }

        if (puller.Pulling != patient)
        {
            if (state.CasualtyPullStarted || !state.Observations.TryGetValue(patient, out var observed)
                || now - observed.SeenAt > TimeSpan.FromSeconds(5))
            {
                EndCasualtyRescue(npc, raid);
                return;
            }

            if (!_interaction.InRangeUnobstructed(npc.Owner, patient))
            {
                TrackCasualtyProgress(state, rescuer.Coordinates, observed.Position, now);
                TryMoveTo(npc, raid, observed.Position, 1.1f, patient);
                return;
            }

            StopMoving(npc);
            if (!CanStartAction(npc))
                return;

            state.NextCasualtyStep = now + TimeSpan.FromSeconds(1);
            if (!TryChooseCasualtyDropoff(npc, raid, patientTransform, out var goal) ||
                puller.NeedsHands && !TryFreeCasualtyHand(npc, raid))
            {
                EndCasualtyRescue(npc, raid);
                return;
            }

            if (!_pulling.TryStartPull(npc, patient, puller, pullable) || puller.Pulling != patient)
                return;

            SetCasualtyDropoff(state, raid, goal, now);
            state.CasualtyPullStarted = true;
            QueueCue(state, RaidCue.RescueStarted, patient);
        }

        if (state.CasualtyDropoff is not { } dropoff)
            return;

        if (state.CasualtyPhase != raid.Phase || state.CasualtyShuttle != raid.Shuttle
            || !CanCarryBetween(raid, rescuer.GridUid, _transform.GetGrid(dropoff))
            || now >= state.NextCasualtySafetyCheck && (!CasualtyFloorSafe(dropoff) || IsCasualtyExposed(dropoff, state.Hostile)
                || raid.Phase == RaidPhase.Extracting && dropoff.EntityId != raid.Shuttle
                && CanCarryBetween(raid, patientTransform.GridUid, raid.Shuttle) && !WaitingForBloodlineRescue(raid)))
        {
            if (!TryChooseCasualtyDropoff(npc, raid, patientTransform, out var replacement))
            {
                EndCasualtyRescue(npc, raid);
                return;
            }

            if (!SameRoutePoint(dropoff, replacement, .4f))
                SetCasualtyDropoff(state, raid, replacement, now);

            dropoff = replacement;
            state.CasualtyPhase = raid.Phase;
            state.CasualtyShuttle = raid.Shuttle;
        }

        if (now >= state.NextCasualtySafetyCheck)
            state.NextCasualtySafetyCheck = now + TimeSpan.FromSeconds(2);
        TrackCasualtyProgress(state, patientTransform.Coordinates, dropoff, now);
        if (patientTransform.GridUid != dropoff.EntityId
            || !patientTransform.Coordinates.TryDistance(EntityManager, dropoff, out var remaining) || remaining > CasualtyDropRadius
            || !_interaction.InRangeUnobstructed(patient, dropoff, CasualtyDropRadius, CollisionGroup.Impassable)
            || !CasualtyFloorSafe(patientTransform.Coordinates) || IsCasualtyExposed(patientTransform.Coordinates, state.Hostile))
        {
            TryMoveTo(npc, raid, dropoff, .35f);
            return;
        }

        if (!_pulling.TryStopPull(patient, pullable, npc.Owner))
            return;

        ally.CasualtyShelter = patientTransform.Coordinates;
        raid.CompletedCasualtyTransfers++;
        EndCasualtyRescue(npc, raid);
        QueueCue(state, RaidCue.RescueDelivered, patient);
    }

    private bool TryFreeCasualtyHand(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid)
    {
        if (_hands.TryGetEmptyHand(npc.Owner, out _))
            return true;

        foreach (var held in _hands.EnumerateHeld(npc.Owner))
        {
            if (held == raid.NuclearDisk || held == raid.Payload)
                continue;
            if (TryComp(held, out WieldableComponent? wield) && wield.Wielded &&
                _wield.TryUnwield(held, wield, npc) && _hands.TryGetEmptyHand(npc.Owner, out _))
                return true;
            if (TryStow(npc, held))
                return _hands.TryGetEmptyHand(npc.Owner, out _);
        }
        return false;
    }

    private static void SetCasualtyDropoff(AutonomousRaiderComponent state, AutonomousRaidComponent raid,
        EntityCoordinates destination, TimeSpan now)
    {
        state.CasualtyDropoff = destination;
        state.CasualtyPhase = raid.Phase;
        state.CasualtyShuttle = raid.Shuttle;
        state.CasualtyBestDistance = float.PositiveInfinity;
        state.CasualtyProgressBy = now + CasualtyStall;
        state.NextCasualtySafetyCheck = now + TimeSpan.FromSeconds(2);
    }

    private void TrackCasualtyProgress(AutonomousRaiderComponent state, EntityCoordinates current, EntityCoordinates goal, TimeSpan now)
    {
        if (current.TryDistance(EntityManager, goal, out var distance) && distance + .35f < state.CasualtyBestDistance)
        {
            state.CasualtyBestDistance = distance;
            state.CasualtyProgressBy = now + CasualtyStall;
        }
    }

    private bool TryChooseCasualtyDropoff(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent patient, out EntityCoordinates destination)
    {
        destination = default;
        if (patient.GridUid is not { } uid || !TryComp(uid, out MapGridComponent? grid))
            return false;

        var canBoard = !WaitingForBloodlineRescue(raid) && CanCarryBetween(raid, uid, raid.Shuttle);
        if (canBoard && (raid.Phase == RaidPhase.Extracting || uid == raid.Shuttle)
            && TryCasualtyShuttleDropoff(npc, raid, out destination))
            return true;

        if (raid.Phase != RaidPhase.Extracting || !canBoard)
        {
            foreach (var member in raid.Members)
            {
                if (member == npc.Owner || !TryComp(member, out AutonomousRaiderComponent? medic)
                    || medic.Role != RaidRole.Medic || !IsOperative(member)
                    || !npc.Comp.Observations.TryGetValue(member, out var seen) || seen.Position.EntityId != uid
                    || _time.CurTime - seen.SeenAt > TimeSpan.FromSeconds(3)
                    || !patient.Coordinates.TryDistance(EntityManager, seen.Position, out var distance) || distance < 2.5f
                    || !CasualtyFloorSafe(seen.Position) || IsCasualtyExposed(seen.Position, npc.Comp.Hostile))
                    continue;

                destination = seen.Position;
                return true;
            }
        }

        if (canBoard && TryCasualtyShuttleDropoff(npc, raid, out destination))
            return true;

        var origin = _map.TileIndicesFor(uid, grid, patient.Coordinates);
        var slot = SearchSlot(npc, raid);
        for (var ring = 0; ring < 2; ring++)
        {
            for (var i = 0; i < SearchDirections.Length; i++)
            {
                var heading = SearchDirections[(slot + i) % SearchDirections.Length];
                var index = origin + heading * (ring == 0 ? 3 : 6);
                var point = _map.GridTileToLocal(uid, grid, index);
                if (IsRaidWaypointBlocked(npc.Comp, point) || !CasualtyFloorSafe(point)
                    || IsCasualtyExposed(point, npc.Comp.Hostile)
                    || !_interaction.InRangeUnobstructed(_transform.ToMapCoordinates(patient.Coordinates),
                        _transform.ToMapCoordinates(point), SightRange + 1, CollisionGroup.Impassable))
                    continue;

                destination = point;
                return true;
            }
        }
        return false;
    }

    private bool TryCasualtyShuttleDropoff(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        out EntityCoordinates destination)
    {
        destination = npc.Comp.StagingPosition;
        if (destination.EntityId == raid.Shuttle && CasualtyFloorSafe(destination)
            && !IsCasualtyExposed(destination, npc.Comp.Hostile) && !IsRaidWaypointBlocked(npc.Comp, destination))
            return true;

        if (raid.SupplyPosition is not { } supplies || supplies.EntityId != raid.Shuttle ||
            !CasualtyFloorSafe(supplies) || IsCasualtyExposed(supplies, npc.Comp.Hostile) || IsRaidWaypointBlocked(npc.Comp, supplies))
            return false;

        destination = supplies;
        return true;
    }
}
