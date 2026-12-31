// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Server.NPC.Components;
using Content.Server.NPC.HTN;
using Content.Server.NPC.Systems;
using Content.Shared.Buckle.Components;
using Content.Shared.DoAfter;
using Content.Shared.Mind.Components;
using Content.Server.Shuttles.Components;
using Content.Shared.Atmos.Components;
using Content.Shared.Doors.Components;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Content.Shared.Physics;
using Content.Shared.NPC;
using Content.Shared.SS220.AutonomousRaid;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private SharedPhysicsSystem _raidNavigationPhysics = default!;
    [Dependency] private NPCSystem _raidNpc = default!;

    private bool UpdateRaidNavigationWatchdog(Entity<AutonomousRaiderComponent> npc, HTNComponent brain,
        TransformComponent xform, AutonomousRaidComponent raid, TimeSpan now)
    {
        var state = npc.Comp;
        if (!_raidNpc.Enabled || TryComp(npc, out MindContainerComponent? mind) && mind.HasMind)
            return true;

        if (state.RecoveringFromFall || state.Surrendered || raid.Phase is not (RaidPhase.Active or RaidPhase.Extracting))
        {
            if (state.WatchdogDetour != null)
                FinishWatchdogDetour(npc, now);
            PauseRaidWatchdog(state, now);
            return false;
        }

        if (now >= state.NextWatchdogWake && (!HasComp<ActiveNPCComponent>(npc) || brain.Plan == null && !brain.Planning))
        {
            state.NextWatchdogWake = now + TimeSpan.FromSeconds(3);
            if (!HasComp<ActiveNPCComponent>(npc))
                _raidNpc.WakeNPC(npc.Owner, brain);

            _htn.Replan(brain);
        }

        if (xform.GridUid == null || state.PerformingEva || !_blocker.CanMove(npc)
            || TryComp(npc, out BuckleComponent? buckle) && buckle.Buckled
            || TryComp(npc, out DoAfterComponent? doing) && doing.DoAfters.Count > 0
            || TryComp(npc, out NPCSteeringComponent? activeSteering) && _raidDoAfter.IsRunning(activeSteering.DoAfterId)
            || state.DoorBreakTarget != null && now < state.DoorBreakTouch + TimeSpan.FromSeconds(1.6)
                && now < state.DoorBreakProgress + DoorWorkTimeout
            || state.Intent is RaidIntent.Pilot or RaidIntent.Surrender or RaidIntent.Captive
            || state.Intent == RaidIntent.Hold && now < state.PauseForConversationUntil
            || xform.GridUid == raid.Shuttle && (raid.Phase == RaidPhase.Extracting
                || raid.Pilot == npc.Owner && raid.Members.Count >= 4
                || raid.Phase == RaidPhase.Active && raid.StationRendezvous == null))
        {
            if (state.WatchdogDetour != null)
                FinishWatchdogDetour(npc, now);
            PauseRaidWatchdog(state, now);
            return false;
        }

        if (state.WatchdogDetour != null)
        {
            if (ShouldInterruptRaidDetour(npc) || state.NeedsAir || now >= state.WatchdogDetourUntil)
            {
                FinishWatchdogDetour(npc, now);
                return false;
            }

            if (brain.Plan == null && !brain.Planning)
                RunWatchdogDetour(npc, raid, now);
            return state.WatchdogDetour != null;
        }

        if (now < state.NextWatchdogSample)
            return false;

        state.NextWatchdogSample = now + TimeSpan.FromSeconds(1);
        var position = xform.Coordinates;
        var movement = 0f;
        if (state.WatchdogPosition is not { } last || !last.TryDistance(EntityManager, position, out movement)
            || movement > .55f)
        {
            state.WatchdogPosition = position;
            state.WatchdogMovementAt = now;
            if (state.WatchdogAttempts > 0 && movement > .55f && now >= state.NextWatchdogRetry)
                state.WatchdogAttempts--;
        }

        var expected = GetWatchdogGoal(npc, raid, xform, out var goal);
        if (!expected)
        {
            state.WatchdogMovementAt = now;
            state.WatchdogGoalProgressAt = now;
            state.WatchdogGoal = null;
            return false;
        }

        var pathCount = TryComp(npc, out NPCSteeringComponent? steering) ? steering.CurrentPath.Count : 0;
        if (goal is { } desired && position.TryDistance(EntityManager, desired, out var distance))
        {
            if (state.WatchdogGoal is not { } previousGoal || !SameRoutePoint(previousGoal, desired, 1f))
            {
                state.WatchdogGoal = desired;
                state.WatchdogBestDistance = distance;
                state.WatchdogPathCount = pathCount > 0 ? pathCount : int.MaxValue;
                state.WatchdogGoalProgressAt = now;
            }
            else if (distance + .4f < state.WatchdogBestDistance || pathCount > 0 && pathCount < state.WatchdogPathCount)
            {
                state.WatchdogBestDistance = Math.Min(distance, state.WatchdogBestDistance);
                if (pathCount > 0)
                    state.WatchdogPathCount = Math.Min(pathCount, state.WatchdogPathCount);
                state.WatchdogGoalProgressAt = now;
            }
        }
        else
            state.WatchdogGoal = null;

        var still = now - state.WatchdogMovementAt >= TimeSpan.FromSeconds(state.Intent == RaidIntent.Hold ? 8 : 6);
        var circling = state.WatchdogGoal != null && now - state.WatchdogGoalProgressAt >= TimeSpan.FromSeconds(16);
        if ((!still && !circling) || now < state.NextWatchdogRetry)
            return false;

        if (goal != null && TryUnblockDoor(npc))
        {
            state.NextWatchdogRetry = now + TimeSpan.FromSeconds(1);
            return false;
        }

        state.WatchdogAttempts = Math.Min(4, state.WatchdogAttempts + 1);
        state.WatchdogRecoveries++;
        state.NextWatchdogRetry = now + TimeSpan.FromSeconds(3 + 2 * state.WatchdogAttempts);
        state.WatchdogMovementAt = now;
        state.WatchdogGoalProgressAt = now;
        state.ExploreUntil = now;
        Log.Debug($"Raid navigation recovery: {npc.Owner} intent={state.Intent} attempt={state.WatchdogAttempts} stationary={still} circling={circling}.");

        if (state.ApproachWaypoint is { } blockedApproach)
            RememberBlockedWaypoint(state, blockedApproach, now);
        else if (goal is { } blockedGoal && state.Intent != RaidIntent.Hold)
            RememberBlockedWaypoint(state, blockedGoal, now);

        if (state.Target is { } target && !TerminatingOrDeleted(target) && state.Intent != RaidIntent.Hold
            && state.WatchdogAttempts >= 2 && state.Intent is not (RaidIntent.Treat or RaidIntent.Rescue or RaidIntent.Fight))
        {
            state.FailedTarget = target;
            state.RetryTargetAfter = now + TimeSpan.FromSeconds(10);
        }

        ResetRoute(state);
        StopMoving(npc);
        _htn.Replan(brain);

        if (!state.NeedsAir && FindStepBack(npc.Owner, xform) is { } detour)
        {
            state.WatchdogDetour = detour;
            state.WatchdogPursuitTarget = state.Intent == RaidIntent.Fight ? state.Target : null;
            state.WatchdogManualStep = xform.GridUid is { } gridUid && TryComp(gridUid, out MapGridComponent? grid)
                && IsBlockedStandingTile(gridUid, grid, _map.TileIndicesFor(gridUid, grid, xform.Coordinates));
            state.FirePosition = null;
            state.WatchdogDetourUntil = now + TimeSpan.FromSeconds(3.2);
            if (brain.Plan == null && !brain.Planning)
                RunWatchdogDetour(npc, raid, now);
            return state.WatchdogDetour != null;
        }

        state.NextDecision = now;
        return false;
    }

    private bool GetWatchdogGoal(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, out EntityCoordinates? goal)
    {
        var state = npc.Comp;
        goal = state.Destination;
        if (state.Intent == RaidIntent.Fight)
        {
            if (!TryComp(npc, out NPCSteeringComponent? pursuit))
                return false;

            goal = pursuit.Coordinates;
            return !xform.Coordinates.TryDistance(EntityManager, pursuit.Coordinates, out var remaining)
                || remaining > pursuit.Range || !_interaction.InRangeUnobstructed(npc, pursuit.Coordinates, pursuit.Range + .05f);
        }

        if (state.Intent == RaidIntent.Hold)
        {
            goal = null;
            return xform.GridUid != raid.Shuttle || raid.Phase == RaidPhase.Active && raid.StationRendezvous != null;
        }

        if (state.Intent == RaidIntent.Move)
        {
            if (goal is not { } destination || TerminatingOrDeleted(destination.EntityId))
                return true;

            return !xform.Coordinates.TryDistance(EntityManager, destination, out var distance) || distance > .65f
                || !_interaction.InRangeUnobstructed(npc, destination, .7f);
        }

        if (state.Intent is not (RaidIntent.Use or RaidIntent.Loot or RaidIntent.Repair or RaidIntent.Treat or RaidIntent.Rescue))
            return false;

        if (state.Target is not { } target || TerminatingOrDeleted(target))
            return true;

        if (target == npc.Owner)
            return false;

        goal = Transform(target).Coordinates;
        var range = state.Intent == RaidIntent.Use && raid.Mission.Kind == RaidMission.Assault
            ? 1.65f : Content.Shared.Interaction.SharedInteractionSystem.InteractionRange;
        return !_interaction.InRangeUnobstructed(npc.Owner, target, range);
    }

    private bool ShouldInterruptRaidDetour(Entity<AutonomousRaiderComponent> npc)
    {
        var state = npc.Comp;
        if (state.Hostile is not { } hostile)
            return false;
        if (hostile != state.WatchdogPursuitTarget || state.Intent != RaidIntent.Fight
            || TerminatingOrDeleted(hostile) || IsProtectedHostage(hostile))
            return true;
        if (!_blocker.CanAttack(npc) || !CanSee(npc, hostile, SightRange))
            return false;
        if (_interaction.InRangeUnobstructed(npc.Owner, hostile, 1.25f))
            return true;
        if (FindGun(npc, _time.CurTime) is not { } gun || _guns.GetAmmoCount(gun) <= 0
            || !TryComp(gun, out Content.Shared.Weapons.Ranged.Components.GunComponent? weapon)
            || !_interaction.InRangeUnobstructed(npc.Owner, hostile, SightRange, ClearFireMask))
            return false;

        var origin = _transform.GetWorldPosition(npc);
        return SafeLineOfFire(npc, hostile, _transform.GetWorldPosition(hostile) - origin, origin, weapon);
    }

    private bool RunWatchdogDetour(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TimeSpan now)
    {
        var state = npc.Comp;
        if (state.WatchdogDetour is not { } detour)
            return false;

        if (raid.Phase is not (RaidPhase.Active or RaidPhase.Extracting)
            || state.Surrendered || now >= state.WatchdogDetourUntil || ShouldInterruptRaidDetour(npc) || state.NeedsAir
            || !_blocker.CanMove(npc) || TryComp(npc, out DoAfterComponent? doing) && doing.DoAfters.Count > 0)
        {
            FinishWatchdogDetour(npc, now);
            return false;
        }

        if (state.WatchdogManualStep && TryComp(npc, out InputMoverComponent? mover))
        {
            var xform = Transform(npc);
            var offset = _transform.ToMapCoordinates(detour).Position - _transform.GetWorldPosition(xform);
            if (xform.GridUid == detour.EntityId && offset.LengthSquared() is > .12f and < 4f)
            {
                mover.CurTickSprintMovement = Vector2.Zero;
                mover.CurTickWalkMovement = (-mover.RelativeRotation).RotateVec(Vector2.Normalize(offset));
                mover.LastInputTick = _time.CurTick;
                mover.LastInputSubTick = ushort.MaxValue;
            }
            else
                FinishWatchdogDetour(npc, now);
            return true;
        }

        if (TryMoveTo(npc, raid, detour, .35f))
            FinishWatchdogDetour(npc, now);

        return true;
    }

    private void FinishWatchdogDetour(Entity<AutonomousRaiderComponent> npc, TimeSpan now)
    {
        var state = npc.Comp;
        if (state.WatchdogManualStep && TryComp(npc, out InputMoverComponent? mover))
        {
            mover.CurTickSprintMovement = Vector2.Zero;
            mover.CurTickWalkMovement = Vector2.Zero;
        }

        state.WatchdogManualStep = false;
        state.WatchdogPursuitTarget = null;
        state.WatchdogDetour = null;
        state.WatchdogDetourUntil = TimeSpan.Zero;
        state.WatchdogPosition = Transform(npc.Owner).Coordinates;
        state.WatchdogMovementAt = now;
        ResetRoute(state);
        StopMoving(npc);
        state.NextDecision = now;
    }

    private static void PauseRaidWatchdog(AutonomousRaiderComponent state, TimeSpan now)
    {
        state.WatchdogPosition = null;
        state.WatchdogGoal = null;
        state.WatchdogMovementAt = now;
        state.WatchdogGoalProgressAt = now;
        state.WatchdogPathCount = 0;
        state.WatchdogAttempts = 0;
    }

    private bool IsRaidWaypointBlocked(AutonomousRaiderComponent state, EntityCoordinates point)
    {
        foreach (var (position, until) in state.BlockedWaypoints)
        {
            if (_time.CurTime < until && SameRoutePoint(position, point, .6f))
                return true;
        }

        return false;
    }

    private void RememberBlockedWaypoint(AutonomousRaiderComponent state, EntityCoordinates point, TimeSpan now)
    {
        if (state.BlockedWaypoints.Count >= 24 && !state.BlockedWaypoints.ContainsKey(point))
        {
            EntityCoordinates? oldestPoint = null;
            var oldest = TimeSpan.MaxValue;
            foreach (var (position, until) in state.BlockedWaypoints)
            {
                if (until >= oldest)
                    continue;
                oldest = until;
                oldestPoint = position;
            }

            if (oldestPoint is { } expired)
                state.BlockedWaypoints.Remove(expired);
        }

        state.BlockedWaypoints[point] = now + TimeSpan.FromSeconds(12);
    }

    private bool RecoverOffGrid(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TransformComponent xform)
    {
        if (xform.GridUid != null || raid.Phase is not (RaidPhase.Active or RaidPhase.Extracting))
            return false;

        var target = raid.Phase == RaidPhase.Extracting && !WaitingForBloodlineRescue(raid) ? raid.Shuttle : raid.StationGrid;
        if (raid.Phase == RaidPhase.Active && npc.Comp.Destination is { } goal && _transform.GetGrid(goal) is { } goalGrid
            && (goalGrid == raid.Shuttle || goalGrid == raid.StationGrid))
            target = goalGrid;
        if (TerminatingOrDeleted(target) || Transform(target).MapID != xform.MapID)
            target = target == raid.Shuttle ? raid.StationGrid : raid.Shuttle;

        if (TerminatingOrDeleted(target) || Transform(target).MapID != xform.MapID)
            return false;

        TryCrossOpenSpace(npc, xform, target, raid);
        return true;
    }

    private bool TryCrossOpenSpace(Entity<AutonomousRaiderComponent> npc, TransformComponent xform, EntityUid? targetGrid,
        AutonomousRaidComponent raid)
    {
        if (targetGrid == xform.GridUid || (targetGrid != raid.Shuttle && targetGrid != raid.StationGrid))
            return false;

        if (targetGrid is not { } destinationGrid || TerminatingOrDeleted(destinationGrid)
            || Transform(destinationGrid).MapID != xform.MapID)
            return false;

        if ((xform.GridUid == raid.Shuttle || xform.GridUid == raid.StationGrid) && raid.ShipAirlock is { } dock
            && TryComp(dock, out DockingComponent? docking) && docking.DockedWith == raid.StationAirlock
            && raid.RoutePortal >= 0)
            return false;

        var state = npc.Comp;
        var now = _time.CurTime;
        var world = _transform.GetWorldPosition(xform);
        var boarding = targetGrid == raid.StationGrid;
        if (state.EvaDestinationGrid != destinationGrid)
        {
            state.EvaDestinationGrid = destinationGrid;
            state.EvaEntryDoor = null;
            state.EvaExitDoor = null;
            state.EvaAtEntryApproach = false;
            state.EvaDetour = null;
            state.EvaPreviousDetour = null;
            state.NextEvaDoorSearch = TimeSpan.Zero;
            state.NextEvaExitSearch = TimeSpan.Zero;
            ResetEvaProgress(state);
        }

        if (xform.GridUid is { } sourceGrid && state.EvaSourceGrid != sourceGrid)
        {
            state.EvaSourceGrid = sourceGrid;
            state.EvaExitDoor = null;
            state.NextEvaDoorSearch = TimeSpan.Zero;
            state.NextEvaExitSearch = TimeSpan.Zero;
            ResetEvaProgress(state);
        }

        if (xform.GridUid != null && !CanSpacewalk(npc))
        {
            if (now >= state.NextEvaSuitCheck)
            {
                state.NextEvaSuitCheck = now + TimeSpan.FromSeconds(1.5);
                PrepareSuit(npc.Owner);
                TryConnectAir(npc);
            }

            if (!CanSpacewalk(npc))
            {
                StopMoving(npc);
                QueueCue(state, RaidCue.Equipment);
                return true;
            }
        }

        if (xform.GridUid == null)
            TryConnectAir(npc);

        var preferredEntry = boarding ? raid.StationAirlock : raid.ShipAirlock;
        var preferredExit = boarding ? raid.ShipAirlock : raid.StationAirlock;
        if (!IsEvaAirlockUsable(npc, state.EvaEntryDoor, destinationGrid, out var entryExterior))
        {
            if (now >= state.NextEvaDoorSearch)
            {
                state.EvaEntryDoor = SelectEvaAirlock(npc, destinationGrid, world, preferredEntry);
                state.EvaAtEntryApproach = false;
                state.EvaDetour = null;
                state.EvaPreviousDetour = null;
                state.NextEvaDoorSearch = now + TimeSpan.FromSeconds(1.5);
            }

            if (!IsEvaAirlockUsable(npc, state.EvaEntryDoor, destinationGrid, out entryExterior))
            {
                BrakeOrHoldEva(npc, xform);
                return true;
            }
        }

        EntityCoordinates flightTarget;
        if (xform.GridUid is { } source)
        {
            if (!IsEvaAirlockUsable(npc, state.EvaExitDoor, source, out var exitExterior))
            {
                if (now >= state.NextEvaExitSearch)
                {
                    var expectedExit = preferredExit;
                    state.EvaExitDoor = SelectEvaAirlock(npc, source, _transform.ToMapCoordinates(entryExterior).Position, expectedExit);
                    state.NextEvaExitSearch = now + TimeSpan.FromSeconds(1.5);
                }

                if (!IsEvaAirlockUsable(npc, state.EvaExitDoor, source, out exitExterior))
                {
                    StopMoving(npc);
                    return true;
                }
            }

            var exitDoor = state.EvaExitDoor!.Value;
            if (!_interaction.InRangeUnobstructed(npc.Owner, exitDoor, 1.5f) && !state.PerformingEva)
            {
                if (state.ApproachTarget == exitDoor && state.FailedMoves >= 3)
                {
                    RememberRefusedDoor(npc, exitDoor);
                    state.EvaExitDoor = null;
                    ResetRoute(state);
                    StopMoving(npc);
                    return true;
                }

                SteerToInteraction(npc, xform, exitDoor, Transform(exitDoor).Coordinates, 1.5f);
                return true;
            }

            if (GetClosedPassageLayer(exitDoor) is { } exitLayer && TryComp(exitLayer, out DoorComponent? exitComponent)
                && !state.PerformingEva)
            {
                StopMoving(npc);
                if (!OperateDoor(npc, exitLayer, exitComponent))
                {
                    RememberRefusedDoor(npc, exitDoor);
                    state.EvaExitDoor = null;
                }
                return true;
            }

            flightTarget = exitExterior;
        }
        else
        {
            var entryDoor = state.EvaEntryDoor!.Value;
            var outside = _transform.ToMapCoordinates(entryExterior);
            var exteriorDistance = Vector2.DistanceSquared(outside.Position, world);
            if (!state.EvaAtEntryApproach && exteriorDistance < .75f * .75f)
            {
                state.EvaAtEntryApproach = true;
                ResetEvaProgress(state);
            }

            if (!state.EvaAtEntryApproach)
                flightTarget = GetEvaExteriorRoute(npc, xform, destinationGrid, entryExterior);
            else
            {
                var doorCoordinates = Transform(entryDoor).Coordinates;
                var interior = new EntityCoordinates(entryExterior.EntityId,
                    doorCoordinates.Position + (doorCoordinates.Position - entryExterior.Position) * .5f);

                if (GetClosedPassageLayer(entryDoor) is { } entryLayer && TryComp(entryLayer, out DoorComponent? entryComponent)
                    && _interaction.InRangeUnobstructed(npc.Owner, entryLayer, 1.5f))
                {
                    if (!OperateDoor(npc, entryLayer, entryComponent))
                    {
                        RememberRefusedDoor(npc, entryDoor);
                        state.EvaEntryDoor = null;
                        state.NextEvaDoorSearch = TimeSpan.Zero;
                        state.NextEvaExitSearch = TimeSpan.Zero;
                    }

                    BrakeOrHoldEva(npc, xform);
                    return true;
                }

                flightTarget = interior;
            }
        }

        if (!PrepareEvaMovement(npc, xform, out var mover))
            return true;

        var target = _transform.ToMapCoordinates(flightTarget).Position;
        if (CheckEvaProgress(npc, xform, target))
        {
            var failed = xform.GridUid == null ? state.EvaEntryDoor : state.EvaExitDoor;
            if (failed is { } blocked && !TerminatingOrDeleted(blocked))
                RememberRefusedDoor(npc, blocked);

            if (xform.GridUid == null)
            {
                state.EvaEntryDoor = null;
                state.EvaAtEntryApproach = false;
                state.EvaDetour = null;
                state.EvaPreviousDetour = null;
            }
            else
                state.EvaExitDoor = null;

            state.NextEvaDoorSearch = TimeSpan.Zero;

            state.NextEvaExitSearch = TimeSpan.Zero;
            ResetEvaProgress(state);
            BrakeOrHoldEva(npc, xform);
            return true;
        }

        ApplyEvaMovement(npc, mover, target - world);
        return true;
    }

    private bool IsEvaAirlockUsable(Entity<AutonomousRaiderComponent> npc, EntityUid? candidate, EntityUid grid,
        out EntityCoordinates exterior)
    {
        exterior = default;
        if (candidate is not { } door || TerminatingOrDeleted(door) || Transform(door).GridUid != grid
            || !TryComp(door, out DoorComponent? component) || !TryGetExteriorWaypoint(door, out exterior, requireSafeAtmosphere: false))
            return false;

        if (npc.Comp.DoorCooldowns.TryGetValue(door, out var retry) && _time.CurTime < retry)
            return false;

        if (GetClosedPassageLayer(door) is not { } layer)
            return true;

        return TryComp(layer, out DoorComponent? blocker)
            && GetRaidDoorCost(npc, layer, blocker, _time.CurTime) > 0f;
    }

    private EntityUid? SelectEvaAirlock(Entity<AutonomousRaiderComponent> npc, EntityUid gridUid, Vector2 approach, EntityUid? preferred)
    {
        if (!TryComp(gridUid, out MapGridComponent? grid))
            return null;

        var candidates = FindExteriorDoors((gridUid, grid), approach, 12, npc.Comp.DoorCooldowns,
            _time.CurTime, requireSafeAtmosphere: false);
        float best = float.PositiveInfinity;
        EntityUid? selected = null;
        if (IsEvaAirlockUsable(npc, preferred, gridUid, out var preferredOutside) && preferred is { } preferredDoor
            && TryComp(preferredDoor, out DoorComponent? preferredComp))
        {
            var cost = GetRaidDoorCost(npc, preferredDoor, preferredComp, _time.CurTime);
            if (cost > 0f)
            {
                best = Vector2.Distance(_transform.ToMapCoordinates(preferredOutside).Position, approach) + cost
                    + EvaAirlockCongestion(npc, preferredDoor);
                selected = preferredDoor;
            }
        }

        foreach (var candidate in candidates)
        {
            if (!TryComp(candidate.Door, out DoorComponent? component))
                continue;

            var cost = GetRaidDoorCost(npc, candidate.Door, component, _time.CurTime);
            if (cost <= 0f)
                continue;

            var score = MathF.Sqrt(candidate.Distance) + cost + EvaAirlockCongestion(npc, candidate.Door);
            if (score >= best)
                continue;
            best = score;
            selected = candidate.Door;
        }

        return selected;
    }

    private float EvaAirlockCongestion(Entity<AutonomousRaiderComponent> npc, EntityUid door)
    {
        if (!TryComp(npc.Comp.Raid, out AutonomousRaidComponent? raid))
            return 0f;

        var users = 0;
        foreach (var member in raid.Members)
        {
            if (member == npc.Owner || !TryComp(member, out AutonomousRaiderComponent? state))
                continue;
            if (state.EvaEntryDoor == door || state.EvaExitDoor == door)
                users++;
        }

        return Math.Min(18f, users * 2.5f);
    }

    private const float EvaRayDistance = 36f;

    private EntityCoordinates GetEvaExteriorRoute(Entity<AutonomousRaiderComponent> npc, TransformComponent xform,
        EntityUid gridUid, EntityCoordinates exterior)
    {
        var state = npc.Comp;
        var now = _time.CurTime;
        if (now < state.NextEvaPathCheck && state.EvaSegmentTarget is { } cached &&
            cached.IsValid(EntityManager) && _transform.GetMap(cached) == xform.MapUid)
            return cached;

        state.NextEvaPathCheck = now + TimeSpan.FromSeconds(.45);
        var start = _transform.ToMapCoordinates(xform.Coordinates);
        var end = _transform.ToMapCoordinates(exterior);
        if (!TryComp(gridUid, out MapGridComponent? grid))
            return xform.Coordinates;

        if (TryEvaSegment(npc.Owner, start, end, out var segment))
        {
            state.EvaDetour = null;
            state.EvaPreviousDetour = null;
            var point = segment.Equals(end) ? exterior : _transform.ToCoordinates(segment);
            state.EvaSegmentTarget = point;
            return point;
        }

        if (state.EvaDetour is { } detour)
        {
            var detourMap = _transform.ToMapCoordinates(detour);
            if (Vector2.DistanceSquared(start.Position, detourMap.Position) > .8f * .8f
                && TryEvaSegment(npc.Owner, start, detourMap, out segment))
            {
                var point = segment.Equals(detourMap) ? detour : _transform.ToCoordinates(segment);
                state.EvaSegmentTarget = point;
                return point;
            }

            state.EvaPreviousDetour = detour;
            state.EvaDetour = null;
        }

        var localBounds = grid.LocalAABB;
        Span<Vector2> corners = stackalloc Vector2[]
        {
            new(localBounds.Left - 2f, localBounds.Bottom - 2f),
            new(localBounds.Left - 2f, localBounds.Top + 2f),
            new(localBounds.Right + 2f, localBounds.Bottom - 2f),
            new(localBounds.Right + 2f, localBounds.Top + 2f),
        };

        var score = float.PositiveInfinity;
        var result = xform.Coordinates;
        foreach (var corner in corners)
        {
            var point = new EntityCoordinates(gridUid, corner);
            var mapPoint = _transform.ToMapCoordinates(point);
            var distance = Vector2.Distance(start.Position, mapPoint.Position);
            if (distance < .8f || state.EvaPreviousDetour is { } prior && SameRoutePoint(prior, point, .1f)
                || !TryEvaSegment(npc.Owner, start, mapPoint, out segment))
                continue;

            var total = distance + Vector2.Distance(mapPoint.Position, end.Position);
            if (total >= score)
                continue;
            score = total;
            state.EvaDetour = point;
            result = segment.Equals(mapPoint) ? point : _transform.ToCoordinates(segment);
        }

        state.EvaSegmentTarget = result;
        return result;
    }

    private bool TryEvaSegment(EntityUid npc, MapCoordinates start, MapCoordinates goal, out MapCoordinates segment)
    {
        segment = start;
        if (start.MapId != goal.MapId)
            return false;

        var delta = goal.Position - start.Position;
        if (!float.IsFinite(delta.X) || !float.IsFinite(delta.Y))
            return false;

        var squaredLength = delta.LengthSquared();
        if (!float.IsFinite(squaredLength))
            return false;

        if (squaredLength > EvaRayDistance * EvaRayDistance)
            segment = new MapCoordinates(start.Position + delta * (EvaRayDistance / MathF.Sqrt(squaredLength)), start.MapId);
        else
            segment = goal;

        return _interaction.InRangeUnobstructed(start, segment, EvaRayDistance + .05f, CollisionGroup.Impassable,
            e => e == npc);
    }

    private bool PrepareEvaMovement(Entity<AutonomousRaiderComponent> npc, TransformComponent xform, out InputMoverComponent mover)
    {
        mover = default!;
        SetRaidMagboots(npc, false);
        if (!TryEnableJetpack(npc) || !TryComp(npc, out InputMoverComponent? input))
        {
            if (xform.GridUid != null)
                SetRaidMagboots(npc, true);
            StopMoving(npc);
            QueueCue(npc.Comp, RaidCue.Equipment);
            return false;
        }

        if (!npc.Comp.PerformingEva)
        {
            _steering.Unregister(npc);
            npc.Comp.PerformingEva = true;
            ResetEvaProgress(npc.Comp);
        }

        mover = input;
        return true;
    }

    private void ApplyEvaMovement(Entity<AutonomousRaiderComponent> npc, InputMoverComponent mover, Vector2 offset)
    {
        var velocity = _raidNavigationPhysics.GetMapLinearVelocity(npc.Owner);
        var distance = offset.Length();
        var desired = distance > .05f ? offset / distance * Math.Min(1f, distance / 2f) : Vector2.Zero;
        var input = desired - velocity * .22f;
        if (input.LengthSquared() > 1f)
            input = Vector2.Normalize(input);

        mover.CurTickWalkMovement = Vector2.Zero;
        mover.CurTickSprintMovement = (-mover.RelativeRotation).RotateVec(input);
        mover.LastInputTick = _time.CurTick;
        mover.LastInputSubTick = ushort.MaxValue;
    }

    private void BrakeOrHoldEva(Entity<AutonomousRaiderComponent> npc, TransformComponent xform)
    {
        if (xform.GridUid == null && PrepareEvaMovement(npc, xform, out var mover))
            ApplyEvaMovement(npc, mover, Vector2.Zero);
        else
            StopMoving(npc);
    }

    private bool CheckEvaProgress(Entity<AutonomousRaiderComponent> npc, TransformComponent xform, Vector2 target)
    {
        var state = npc.Comp;
        var now = _time.CurTime;
        if (now < state.NextEvaProgress)
            return false;

        state.NextEvaProgress = now + TimeSpan.FromSeconds(2.5);
        var current = xform.Coordinates;
        var targetChanged = state.EvaProgressTarget is not { } previousTarget
            || Vector2.DistanceSquared(previousTarget, target) > 4f;
        var moved = state.EvaProgressPosition is not { } previous
            || !previous.TryDistance(EntityManager, current, out var displacement) || displacement > .65f;
        state.EvaProgressPosition = current;
        state.EvaProgressTarget = target;

        if (targetChanged || moved || !CanStartAction(npc))
        {
            state.EvaStalls = 0;
            return false;
        }

        state.EvaStalls++;
        return state.EvaStalls >= 2;
    }

    private static void ResetEvaProgress(AutonomousRaiderComponent state)
    {
        state.NextEvaProgress = TimeSpan.Zero;
        state.NextEvaPathCheck = TimeSpan.Zero;
        state.EvaSegmentTarget = null;
        state.EvaProgressPosition = null;
        state.EvaProgressTarget = null;
        state.EvaStalls = 0;
    }

    private void EndRaidEva(EntityUid uid, AutonomousRaiderComponent state)
    {
        if (TryComp(uid, out JetpackUserComponent? active) && TryComp(active.Jetpack, out JetpackComponent? jetpack))
            _jetpacks.SetEnabled(active.Jetpack, jetpack, false, uid);

        SetRaidMagboots(uid, true);
        state.EvaDestinationGrid = null;
        state.EvaSourceGrid = null;
        state.EvaEntryDoor = null;
        state.EvaExitDoor = null;
        state.EvaAtEntryApproach = false;
            state.EvaDetour = null;
            state.EvaPreviousDetour = null;
        ResetEvaProgress(state);
    }
}
