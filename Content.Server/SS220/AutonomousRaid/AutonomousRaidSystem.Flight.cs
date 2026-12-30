// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.NPC.Pathfinding;
using Content.Shared.Physics;
using Content.Server.Power.EntitySystems;
using Content.Server.Nuke;
using Content.Shared.Nuke;
using Robust.Shared.Player;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Events;
using Content.Server.Shuttles.Systems;
using Content.Shared.Database;
using Content.Shared.Doors.Components;
using Content.Shared.IdentityManagement;
using Content.Shared.Interaction;
using Content.Shared.Shuttles.Components;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.Whitelist;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private PathfindingSystem _boardingPaths = default!;
    [Dependency] private ShuttleSystem _shuttles = default!;
    [Dependency] private ShuttleConsoleSystem _consoles = default!;
    [Dependency] private DockingSystem _docking = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;

    private static readonly TimeSpan ExtractionWindow = TimeSpan.FromSeconds(110);
    private static readonly TimeSpan MaximumFlightWait = TimeSpan.FromMinutes(3);

    private void InitializeFlight()
    {
        SubscribeLocalEvent<FTLCompletedEvent>(OnFlightCompleted);
        SubscribeLocalEvent<UndockEvent>(OnUndock);
        SubscribeLocalEvent<DockEvent>(OnRaidDock);
        SubscribeLocalEvent<AutonomousRaidComponent, ComponentShutdown>(OnRaidShutdown);
    }

    private void ConfigureHome(EntityUid home, MapId map)
    {
        if (_shuttles.TryAddFTLDestination(map, true, out _))
            _shuttles.SetFTLWhitelist(home, new EntityWhitelist { Tags = ["Syndicate"] });
    }

    private void UpdateRaid(Entity<AutonomousRaidComponent> raid, TimeSpan now)
    {
        MaintainBloodlineRescue(raid.Comp, now);
        MaintainCasualtyRescues(raid.Comp, now);
        if (raid.Comp.Phase == RaidPhase.Finished)
        {
            UpdateFlightSeating(raid.Comp, now);
            UpdateDialogue(raid, now);
            return;
        }

        AssignCrew(raid.Comp);
        if (raid.Comp.Leader == null)
        {
            var surviving = false;
            foreach (var member in raid.Comp.Members)
            {
                if (!TerminatingOrDeleted(member) && TryComp(member, out AutonomousRaiderComponent? npc)
                    && !npc.Surrendered && !_mobState.IsDead(member))
                {
                    surviving = true;
                    break;
                }
            }

            if (!surviving)
                FinishRaid(raid);
            else if (now >= raid.Comp.PhaseUntil)
                FinishRaid(raid);
            return;
        }

        var shuttleExists = !TerminatingOrDeleted(raid.Comp.Shuttle) && HasComp<ShuttleComponent>(raid.Comp.Shuttle);
        if (!shuttleExists)
        {
            FinishRaid(raid);
            return;
        }

        UpdateFlightSeating(raid.Comp, now);
        switch (raid.Comp.Phase)
        {
            case RaidPhase.Briefing:
                if (now > raid.Comp.PhaseUntil + TimeSpan.FromSeconds(75))
                    FinishRaid(raid);
                break;
            case RaidPhase.Inbound:
            case RaidPhase.Outbound:
                if (raid.Comp.Mission.Kind == RaidMission.Nuclear && CompleteNuclearMission(raid))
                    break;

                if (raid.Comp.ArrivedHome && (!TryComp(raid.Comp.Bomb, out NukeComponent? bomb) || bomb.Status != NukeStatus.ARMED)
                    || now >= raid.Comp.PhaseUntil)
                    FinishRaid(raid);
                break;
            case RaidPhase.Active:
                UpdateBoardingRoute(raid.Comp, now);
                if (TerminatingOrDeleted(raid.Comp.StationGrid) || now >= raid.Comp.PhaseUntil)
                    BeginExtraction(raid.Comp, now);
                else
                    CheckObjective(raid, now);
                break;
            case RaidPhase.Extracting:
                if (!WaitingForBloodlineRescue(raid.Comp))
                    UpdateBoardingRoute(raid.Comp, now);
                if (now > raid.Comp.PhaseUntil + TimeSpan.FromSeconds(60))
                    FinishRaid(raid);
                break;
        }

        UpdateDialogue(raid, now);
    }

    private void AssignCrew(AutonomousRaidComponent raid)
    {
        var currentLeader = raid.Leader is { } leader && IsOperative(leader);
        EntityUid? commander = null;
        EntityUid? pilot = null;
        EntityUid? runner = null;
        var bestLeadership = -1f;
        var bestPilot = -1f;
        var bestRunner = -1f;
        foreach (var uid in raid.Members)
        {
            if (!IsOperative(uid) || !TryComp(uid, out AutonomousRaiderComponent? npc))
                continue;

            var leadership = npc.Discipline + npc.Courage + npc.Composure - npc.Stress;
            if (leadership > bestLeadership)
            {
                bestLeadership = leadership;
                commander = uid;
            }

            var atHelm = Transform(uid).GridUid == raid.Shuttle;
            var pilotScore = npc.TechnicalSkill + (npc.Role == RaidRole.Pilot ? 2 : 0) + (atHelm ? 4 : 0);
            if (pilotScore > bestPilot)
            {
                bestPilot = pilotScore;
                pilot = uid;
            }

            var score = npc.Role switch
            {
                RaidRole.Scout when raid.Mission.Kind == RaidMission.Theft => 3f,
                RaidRole.Engineer when raid.Mission.Kind != RaidMission.Theft => 3f,
                RaidRole.Commander => 1.5f,
                _ => 1f,
            };
            score += npc.TechnicalSkill - npc.Stress;
            if (score > bestRunner)
            {
                bestRunner = score;
                runner = uid;
            }
        }

        raid.Leader = currentLeader ? raid.Leader : commander;
        raid.Pilot = pilot;
        if (raid.MissionActor is not { } current || !IsOperative(current))
            raid.MissionActor = runner;
    }

    private bool CommandsHelm(EntityUid uid, AutonomousRaidComponent raid, TimeSpan now)
    {
        if (uid != raid.Pilot || TerminatingOrDeleted(raid.Console) || Transform(raid.Console).GridUid != raid.Shuttle)
            return false;

        if (WaitingForBloodlineRescue(raid) || !FlightSeatingReady(raid, now))
            return false;

        return raid.Phase switch
        {
            RaidPhase.Briefing => now >= raid.PhaseUntil,
            RaidPhase.Extracting => now >= raid.PhaseUntil || AllEvacuated(raid),
            _ => false,
        };
    }

    private bool AllEvacuated(AutonomousRaidComponent raid)
    {
        foreach (var member in raid.Members)
        {
            if (!TerminatingOrDeleted(member) && !_mobState.IsDead(member)
                && TryComp(member, out AutonomousRaiderComponent? npc) && !npc.Surrendered
                && Transform(member).GridUid != raid.Shuttle)
                return false;
        }

        return true;
    }

    private void RunPilot(Entity<AutonomousRaiderComponent> npc, Entity<AutonomousRaidComponent> raid)
    {
        if (!CommandsHelm(npc, raid.Comp, _time.CurTime)
            || !_interaction.InRangeUnobstructed(npc.Owner, raid.Comp.Console)
            || !TryComp(raid.Comp.Shuttle, out ShuttleComponent? shuttle) || !shuttle.Enabled
            || !TryComp(raid.Comp.Console, out ShuttleConsoleComponent? console) || !console.CanControlShuttle
            || !this.IsPowered(raid.Comp.Console, EntityManager)
            || !Transform(raid.Comp.Console).Anchored
            || console.SubscribedPilots.Exists(entity => entity != npc.Owner && HasComp<ActorComponent>(entity))
            || !_shuttles.CanFTL(raid.Comp.Shuttle, out _))
            return;

        var inbound = raid.Comp.Phase == RaidPhase.Briefing;
        if ((inbound || raid.Comp.Mission.Kind is RaidMission.Nuclear or RaidMission.Bloodline) &&
            !AllEvacuated(raid.Comp) && !CanDepartWithoutStrandedCasualties(raid.Comp, _time.CurTime))
            return;
        var destinationUid = inbound ? raid.Comp.StationGrid
            : raid.Comp.BloodlineRescueStatus == BloodlineRescueState.Arrived && raid.Comp.BloodlineRescueHome is { } rescueHome
                ? rescueHome : raid.Owner;
        if (!TryComp(destinationUid, out TransformComponent? destination)
            || !_shuttles.CanFTLTo(raid.Comp.Shuttle, destination.MapID, raid.Comp.Console)
            || (!inbound && raid.Comp.SafeHarbor == null))
            return;

        SecureRaidWeapons(raid.Comp);

        if (CompOrNull<PilotComponent>(npc)?.Console != raid.Comp.Console && !_consoles.TryPilot(npc, raid.Comp.Console))
            return;

        if (inbound)
            _shuttles.FTLToDock(raid.Comp.Shuttle, shuttle, raid.Comp.StationGrid);
        else if (raid.Comp.SafeHarbor is { } home)
            _shuttles.FTLToCoordinates(raid.Comp.Shuttle, shuttle, home, Angle.Zero);

        _consoles.RemovePilot(npc);
        if (!HasComp<FTLComponent>(raid.Comp.Shuttle))
            return;

        if (!inbound && raid.Comp.Mission.Kind == RaidMission.Theft && raid.Comp.Payload is { } stolen
            && !TerminatingOrDeleted(stolen) && Transform(stolen).GridUid == raid.Comp.Shuttle)
            raid.Comp.ObjectiveAchieved = true;
        raid.Comp.Phase = inbound ? RaidPhase.Inbound : RaidPhase.Outbound;
        raid.Comp.PhaseUntil = _time.CurTime + MaximumFlightWait;
        QueueCue(npc.Comp, RaidCue.Radio);
    }

    private void OnFlightCompleted(ref FTLCompletedEvent ev)
    {
        var now = _time.CurTime;
        var query = EntityQueryEnumerator<AutonomousRaidComponent>();
        while (query.MoveNext(out var uid, out var raid))
        {
            if (!raid.Halted && HandleBloodlineRescueArrival(raid, ref ev, now))
                return;

            if (raid.Shuttle != ev.Entity || raid.Halted)
                continue;

            if (raid.Phase == RaidPhase.Inbound)
            {
                if (!TryComp(raid.StationGrid, out TransformComponent? station) || station.MapUid != ev.MapUid)
                {
                    FinishRaid((uid, raid));
                    return;
                }

                InvalidateBoardingRoute(raid);
                raid.NextRouteCheck = now + TimeSpan.FromSeconds(1);
                LocateDepartment(raid);
                raid.Phase = RaidPhase.Active;
                if (raid.Mission.Kind == RaidMission.Bloodline)
                    StartBloodlineWindow(raid, now);
                else
                    raid.PhaseUntil = now + raid.Mission.Duration;
                if (TryComp(raid.Leader, out AutonomousRaiderComponent? leader))
                    QueueCue(leader, RaidCue.Moving);
            }
            else if (raid.Phase == RaidPhase.Outbound)
            {
                if (raid.Mission.Kind == RaidMission.Bloodline
                    && (raid.SafeHarbor is not { } expected || _transform.GetMap(expected) != ev.MapUid))
                {
                    if (++raid.BloodlineOutboundFailures >= 2)
                        FinishRaid((uid, raid));
                    else
                    {
                        raid.Phase = RaidPhase.Extracting;
                        raid.PhaseUntil = now + ExtractionWindow;
                    }

                    return;
                }

                raid.ArrivedHome = true;
                if (raid.Mission.Kind == RaidMission.Bloodline)
                    raid.ObjectiveAchieved = raid.BloodlineWindowComplete && raid.BloodlinePoints > 0f;
                if (raid.Mission.Kind == RaidMission.Nuclear && CompleteNuclearMission((uid, raid)))
                    return;

                if (raid.Mission.Kind != RaidMission.Nuclear || !TryComp(raid.Bomb, out NukeComponent? bomb)
                    || bomb.Status != NukeStatus.ARMED)
                    FinishRaid((uid, raid));
                else
                    raid.PhaseUntil = now + TimeSpan.FromSeconds(Math.Max(0, bomb.RemainingTime) + 10);
            }

            return;
        }
    }

    private static bool IsRaidConnection(AutonomousRaidComponent raid, EntityUid first, EntityUid second)
    {
        return raid.Shuttle == first && raid.StationGrid == second
            || raid.Shuttle == second && raid.StationGrid == first;
    }

    private void OnRaidDock(DockEvent ev)
    {
        var query = EntityQueryEnumerator<AutonomousRaidComponent>();
        while (query.MoveNext(out _, out var raid))
        {
            if (raid.Phase is not (RaidPhase.Active or RaidPhase.Extracting)
                || !IsRaidConnection(raid, ev.GridAUid, ev.GridBUid))
                continue;

            InvalidateBoardingRoute(raid);
        }
    }

    private void OnUndock(UndockEvent ev)
    {
        var query = EntityQueryEnumerator<AutonomousRaidComponent>();
        while (query.MoveNext(out _, out var raid))
        {
            if (raid.Phase is not (RaidPhase.Active or RaidPhase.Extracting)
                || !IsRaidConnection(raid, ev.GridAUid, ev.GridBUid))
                continue;

            InvalidateBoardingRoute(raid);
        }
    }

    private void OnRaidShutdown(Entity<AutonomousRaidComponent> raid, ref ComponentShutdown args)
    {
        CancelBoardingProbe(raid.Comp);
        ClearBloodlineTracking(raid.Comp);
        CleanupRaidHostages(raid.Comp);
        MaintainCasualtyRescues(raid.Comp, _time.CurTime, releaseAll: true);
    }

    private static void CancelBoardingProbe(AutonomousRaidComponent raid)
    {
        if (raid.BoardingProbe is not { } probe)
            return;

        raid.BoardingProbe = null;
        probe.Cancel.Cancel();
        probe.Cancel.Dispose();
        if (probe.Path.IsFaulted)
            _ = probe.Path.Exception;
    }

    private void InvalidateBoardingRoute(AutonomousRaidComponent raid)
    {
        CancelBoardingProbe(raid);
        raid.ShipAirlock = null;
        raid.StationAirlock = null;
        raid.StationRendezvous = null;
        raid.StationArrivalPoints.Clear();
        raid.ShipArrivalPoints.Clear();
        raid.NextRouteCheck = _time.CurTime + TimeSpan.FromSeconds(1);
        raid.RouteProgressAt = _time.CurTime;
        raid.RouteProgressCount = -1;
        raid.RoutePortal = -1;
    }

    private bool IsUsableDockPair(EntityUid ship, EntityUid station, AutonomousRaidComponent raid, out int portal)
    {
        portal = -1;
        if (TerminatingOrDeleted(ship) || TerminatingOrDeleted(station)
            || Transform(ship).GridUid != raid.Shuttle || Transform(station).GridUid != raid.StationGrid
            || !TryComp(ship, out DockingComponent? a) || !TryComp(station, out DockingComponent? b)
            || a.DockedWith != station || b.DockedWith != ship
            || a.PathfindHandle < 0 || a.PathfindHandle != b.PathfindHandle)
            return false;

        portal = a.PathfindHandle;
        return true;
    }

    private void UpdateBoardingRoute(AutonomousRaidComponent raid, TimeSpan now)
    {
        if (raid.BoardingProbe is { } probe)
        {
            if (!probe.Path.IsCompleted && now < probe.Expires)
                return;

#pragma warning disable RA0004
            var success = probe.Path.IsCompletedSuccessfully
                && probe.Path.Result.Result == PathResult.Path
                && probe.Path.Result.Path.Exists(poly => poly.GraphUid == probe.DestinationGrid);
#pragma warning restore RA0004
            if (success && IsUsableDockPair(probe.ShipDoor, probe.StationDoor, raid, out var portal)
                && portal == probe.Portal)
                PublishBoardingRoute(raid, probe.ShipDoor, probe.StationDoor, probe.ShipPoint, probe.StationPoint, portal);
            else
                RejectDockPair(raid, probe.ShipDoor, now);
            CancelBoardingProbe(raid);
        }

        if (raid.ShipAirlock is { } ship && raid.StationAirlock is { } station)
        {
            if (TerminatingOrDeleted(ship) || TerminatingOrDeleted(station)
                || raid.RoutePortal >= 0 && (!IsUsableDockPair(ship, station, raid, out var current) || current != raid.RoutePortal))
            {
                InvalidateBoardingRoute(raid);
                return;
            }

            var destinationGrid = raid.Phase == RaidPhase.Extracting ? raid.Shuttle : raid.StationGrid;
            var count = 0;
            var stalled = false;
            foreach (var member in raid.Members)
            {
                if (!IsOperative(member) || !TryComp(member, out AutonomousRaiderComponent? npc))
                    continue;

                if (Transform(member).GridUid == destinationGrid)
                    count++;
                else if (npc.Intent == RaidIntent.Move && npc.Destination is { } destination
                    && destination.EntityId == destinationGrid && npc.FailedMoves >= 3)
                    stalled = true;
            }

            if (count != raid.RouteProgressCount || !stalled)
            {
                raid.RouteProgressCount = count;
                raid.RouteProgressAt = now;
            }
            else if (now >= raid.RouteProgressAt + TimeSpan.FromSeconds(12))
            {
                RejectDockPair(raid, ship, now);
                InvalidateBoardingRoute(raid);
            }

            if (raid.RoutePortal < 0 && raid.StationRendezvous != null && now >= raid.NextRouteCheck)
                RefreshBoardingRoute(raid, dockOnly: true);
            return;
        }

        if (now >= raid.NextRouteCheck)
            RefreshBoardingRoute(raid);
    }

    private static void RejectDockPair(AutonomousRaidComponent raid, EntityUid ship, TimeSpan now)
    {
        raid.RejectedDockUntil[ship] = now + TimeSpan.FromSeconds(18);
        raid.NextRouteCheck = now + TimeSpan.FromSeconds(1);
    }

    private void RefreshBoardingRoute(AutonomousRaidComponent raid, bool dockOnly = false)
    {
        if (raid.BoardingProbe != null || raid.StationRendezvous != null && !dockOnly)
            return;

        var now = _time.CurTime;
        raid.NextRouteCheck = now + TimeSpan.FromSeconds(dockOnly ? 8 : 3);
        if (!TryComp(raid.StationGrid, out MapGridComponent? stationGrid)
            || !TryComp(raid.Shuttle, out MapGridComponent? shipGrid)
            || Transform(raid.Shuttle).MapID != Transform(raid.StationGrid).MapID)
            return;

        foreach (var port in _docking.GetDocks(raid.Shuttle))
        {
            if (port.Comp.DockedWith is not { } peer || TerminatingOrDeleted(peer) || Transform(peer).GridUid != raid.StationGrid)
                continue;

            if (raid.RejectedDockUntil.TryGetValue(port, out var retry) && now < retry
                || !IsUsableDockPair(port, peer, raid, out var portal)
                || !TryFindDockInterior((raid.Shuttle, shipGrid), port, out var shipPoint)
                || !TryFindDockInterior((raid.StationGrid, stationGrid), peer, out var stationPoint))
                continue;

            if (raid.Leader is not { } leader || !IsOperative(leader))
                break;

            var extracting = raid.Phase == RaidPhase.Extracting;
            var start = extracting ? stationPoint : shipPoint;
            var end = extracting ? shipPoint : stationPoint;
            var cancel = new CancellationTokenSource();
            var path = _boardingPaths.GetPath(leader, start, end, .3f, cancel.Token,
                _boardingPaths.GetFlags(leader) & ~PathFlags.Smashing);
            raid.BoardingProbe = new RaidBoardingProbe(port, peer, portal, shipPoint, stationPoint,
                end.EntityId, path, cancel, now + TimeSpan.FromSeconds(6));
            return;
        }

        if (dockOnly)
            return;

        const int candidateLimit = 8;
        var stationDoors = FindExteriorDoors((raid.StationGrid, stationGrid),
            _transform.GetWorldPosition(raid.Shuttle), candidateLimit, raid.RejectedDockUntil, now);
        var shipDoors = FindExteriorDoors((raid.Shuttle, shipGrid),
            _transform.GetWorldPosition(raid.StationGrid), candidateLimit, raid.RejectedDockUntil, now);
        if (stationDoors.Count == 0)
            stationDoors = FindExteriorDoors((raid.StationGrid, stationGrid), _transform.GetWorldPosition(raid.Shuttle),
                candidateLimit, raid.RejectedDockUntil, now, requireSafeAtmosphere: false);
        if (shipDoors.Count == 0)
            shipDoors = FindExteriorDoors((raid.Shuttle, shipGrid), _transform.GetWorldPosition(raid.StationGrid),
                candidateLimit, raid.RejectedDockUntil, now, requireSafeAtmosphere: false);

        ExteriorDoorCandidate? bestShip = null;
        ExteriorDoorCandidate? bestStation = null;
        var bestDistance = float.PositiveInfinity;
        foreach (var ship in shipDoors)
        {
            foreach (var station in stationDoors)
            {
                var distance = Vector2.DistanceSquared(ship.Outside, station.Outside);
                if (distance >= bestDistance)
                    continue;

                bestDistance = distance;
                bestShip = ship;
                bestStation = station;
            }
        }

        if (bestShip is { } shipExit && bestStation is { } stationExit)
            PublishBoardingRoute(raid, shipExit.Door, stationExit.Door, shipExit.Interior, stationExit.Interior, -1);
    }

    private void PublishBoardingRoute(AutonomousRaidComponent raid, EntityUid ship, EntityUid station,
        EntityCoordinates shipPoint, EntityCoordinates stationPoint, int portal)
    {
        raid.ShipAirlock = ship;
        raid.StationAirlock = station;
        raid.Rendezvous = shipPoint;
        raid.StationRendezvous = stationPoint;
        raid.RoutePortal = portal;
        raid.RouteProgressAt = _time.CurTime;
        raid.RouteProgressCount = -1;
        BuildArrivalPoints(shipPoint, ship, raid.ShipArrivalPoints);
        BuildArrivalPoints(stationPoint, station, raid.StationArrivalPoints);
        if (TryComp(raid.Leader, out AutonomousRaiderComponent? leader))
            QueueCue(leader, portal >= 0 ? RaidCue.Docked : RaidCue.Moving);
    }

    private void BuildArrivalPoints(EntityCoordinates origin, EntityUid door, List<EntityCoordinates> points)
    {
        points.Clear();
        points.Add(origin);
        if (!TryComp(origin.EntityId, out MapGridComponent? grid))
            return;

        var index = _map.TileIndicesFor(origin.EntityId, grid, origin);
        var doorIndex = _map.TileIndicesFor(origin.EntityId, grid, Transform(door).Coordinates);
        var originPoly = _boardingPaths.GetPoly(origin);
        if (originPoly == null || !originPoly.IsValid())
            return;

        var inward = index - doorIndex;
        var visited = new HashSet<Vector2i> { index };
        var frontier = new Queue<(Vector2i Tile, PathPoly Poly, int Depth)>();
        frontier.Enqueue((index, originPoly, 0));
        while (frontier.TryDequeue(out var current) && points.Count < 20)
        {
            if (current.Depth >= 6)
                continue;

            foreach (var offset in CardinalTiles)
            {
                var next = current.Tile + offset;
                var fromDoor = next - doorIndex;
                if (fromDoor.X * inward.X + fromDoor.Y * inward.Y <= 0 || !visited.Add(next)
                    || !_map.TryGetTileRef(origin.EntityId, grid, next, out var tile) || !IsOpenRaidFloor(tile))
                    continue;

                var point = _map.GridTileToLocal(origin.EntityId, grid, next);
                var adjacent = _boardingPaths.GetPoly(point);
                if (adjacent == null || !adjacent.IsValid() || IsHazardousAir(point))
                    continue;
                if (!current.Poly.Equals(adjacent) && !current.Poly.Neighbors.Contains(adjacent))
                {
                    visited.Remove(next);
                    continue;
                }

                points.Add(point);
                if (points.Count == 20)
                    break;
                frontier.Enqueue((next, adjacent, current.Depth + 1));
            }
        }
        points.Reverse();
    }

    private EntityCoordinates? GetCrossingDestination(AutonomousRaidComponent raid, EntityUid npc, bool boarding)
    {
        if (!boarding && WaitingForBloodlineRescue(raid))
            return null;

        var points = boarding ? raid.StationArrivalPoints : raid.ShipArrivalPoints;
        if (points.Count == 0 || raid.ShipAirlock == null || raid.StationAirlock == null)
            return null;

        var index = Math.Max(0, raid.Members.IndexOf(npc));
        return points[index % points.Count];
    }

    private readonly record struct ExteriorDoorCandidate(EntityUid Door, EntityCoordinates Interior, Vector2 Outside, float Distance);

    private EntityUid? FindExteriorDoor(Entity<MapGridComponent> grid, Vector2 approach)
    {
        var candidates = FindExteriorDoors(grid, approach, 1);
        return candidates.Count > 0 ? candidates[0].Door : null;
    }

    private List<ExteriorDoorCandidate> FindExteriorDoors(Entity<MapGridComponent> grid, Vector2 approach, int limit,
        Dictionary<EntityUid, TimeSpan>? rejectedUntil = null, TimeSpan now = default, bool requireSafeAtmosphere = true)
    {
        var candidates = new List<ExteriorDoorCandidate>(limit);
        var children = Transform(grid).ChildEnumerator;
        while (children.MoveNext(out var candidate))
        {
            if (TerminatingOrDeleted(candidate)
                || rejectedUntil != null && rejectedUntil.TryGetValue(candidate, out var retry) && now < retry
                || !HasComp<AirlockComponent>(candidate) || !Transform(candidate).Anchored
                || TryComp(candidate, out DockingComponent? dock) && dock.DockedWith != null
                || !TryGetExteriorWaypoint(candidate, out var outside, requireSafeAtmosphere))
                continue;

            var origin = _map.TileIndicesFor(grid, Transform(candidate).Coordinates);
            var exteriorIndex = _map.TileIndicesFor(grid, outside);
            var interior = _map.GridTileToLocal(grid, grid, origin - (exteriorIndex - origin) / 2);
            var exterior = _transform.ToMapCoordinates(outside).Position;
            var distance = Vector2.DistanceSquared(exterior, approach);
            if (candidates.Count >= limit && distance >= candidates[^1].Distance)
                continue;

            var index = candidates.Count;
            while (index > 0 && distance < candidates[index - 1].Distance)
                index--;

            candidates.Insert(index, new ExteriorDoorCandidate(candidate, interior, exterior, distance));
            if (candidates.Count > limit)
                candidates.RemoveAt(limit);
        }

        return candidates;
    }

    private static readonly Vector2i[] CardinalTiles = [new(1, 0), new(-1, 0), new(0, 1), new(0, -1)];

    private bool TryGetExteriorWaypoint(EntityUid airlock, out EntityCoordinates outside, bool requireSafeAtmosphere = true)
    {
        outside = default;
        var door = Transform(airlock);
        if (!TryComp(door.GridUid, out MapGridComponent? grid))
            return false;

        var uid = door.GridUid.Value;
        var index = _map.TileIndicesFor(uid, grid, door.Coordinates);
        foreach (var offset in CardinalTiles)
        {
            if (_map.TryGetTileRef(uid, grid, index + offset, out var space) && !space.Tile.IsEmpty
                || _map.TryGetTileRef(uid, grid, index + offset * 2, out var approach) && !approach.Tile.IsEmpty
                || !_map.TryGetTileRef(uid, grid, index - offset, out var interior) || !IsOpenRaidFloor(interior))
                continue;

            var interiorPosition = _map.GridTileToLocal(uid, grid, index - offset);
            if (requireSafeAtmosphere && IsHazardousAir(interiorPosition))
                continue;

            outside = _map.GridTileToLocal(uid, grid, index + offset * 2);
            return true;
        }

        return false;
    }

    private bool IsCrossingFloor(TileRef tile)
    {
        return !tile.Tile.IsEmpty
            && !_turfs.IsTileBlocked(tile, CollisionGroup.MobMask & ~CollisionGroup.MidImpassable);
    }

    private bool TryFindDockInterior(Entity<MapGridComponent> grid, EntityUid door, out EntityCoordinates result)
    {
        result = default;
        var xform = Transform(door);
        var index = _map.TileIndicesFor(grid, xform.Coordinates);
        var normal = xform.LocalRotation.ToWorldVec();
        var outward = new Vector2i((int)MathF.Round(normal.X), (int)MathF.Round(normal.Y));
        if (Math.Abs(outward.X) + Math.Abs(outward.Y) != 1)
            return false;

        var found = false;
        for (var depth = 1; depth <= 3; depth++)
        {
            var inside = index - outward * depth;
            if (!_map.TryGetTileRef(grid, grid, inside, out var tile) || !IsCrossingFloor(tile))
                break;

            var center = _map.GridTileToLocal(grid, grid, inside);
            if (IsHazardousAir(center))
                break;

            result = center;
            found = true;
        }

        return found;
    }

    private void BeginExtraction(AutonomousRaidComponent raid, TimeSpan now)
    {
        if (raid.Phase != RaidPhase.Active)
            return;

        raid.Phase = RaidPhase.Extracting;
        raid.PhaseUntil = now + ExtractionWindow;
        ReleaseHostageState(raid);
        if (raid.Mission.Kind == RaidMission.Bloodline)
        {
            CloseBloodlineWindow(raid);
            StartBloodlineRescue(raid, now);
        }

        raid.NextDialogue = now + TimeSpan.FromSeconds(4);
        if (TryComp(raid.Leader, out AutonomousRaiderComponent? leader))
            QueueCue(leader, RaidCue.Retreat);
    }

    private void FinishRaid(Entity<AutonomousRaidComponent> raid, bool emit = true)
    {
        if (raid.Comp.Phase == RaidPhase.Finished)
            return;

        CancelBoardingProbe(raid.Comp);
        ReleaseHostageState(raid.Comp);
        CloseBloodlineWindow(raid.Comp);
        raid.Comp.Phase = RaidPhase.Finished;
        MaintainCasualtyRescues(raid.Comp, _time.CurTime, releaseAll: true);
        raid.Comp.NextDialogue = _time.CurTime + TimeSpan.FromSeconds(4);
        if (emit && TryComp(raid.Comp.Leader, out AutonomousRaiderComponent? leader))
            QueueCue(leader, raid.Comp.ObjectiveAchieved ? RaidCue.MissionSuccess : RaidCue.MissionFailure);

        _adminLog.Add(LogType.EventStopped, LogImpact.Medium,
            $"Autonomous raid on {ToPrettyString(raid.Comp.Station)} finished: {raid.Comp.Mission.ID}, achieved: {raid.Comp.ObjectiveAchieved}, casualties: {raid.Comp.Casualties}.");
    }
}
