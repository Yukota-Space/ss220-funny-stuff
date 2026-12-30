// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Server.Power.EntitySystems;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Events;
using Content.Shared.Shuttles.Components;
using Robust.Shared.EntitySerialization;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;
using Robust.Shared.Utility;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private static readonly ResPath BloodlineRescuePath = new("/Maps/Shuttles/cargo_syndicate.yml");

    private static bool WaitingForBloodlineRescue(AutonomousRaidComponent raid)
    {
        return raid.Mission.Kind == RaidMission.Bloodline && raid.BloodlineRescueStatus == BloodlineRescueState.Inbound;
    }

    private bool PrepareBloodlineRescue(AutonomousRaidComponent raid)
    {
        if (raid.Mission.Kind != RaidMission.Bloodline || raid.Members.Count == 0)
            return false;

        if (raid.BloodlineRescueStatus == BloodlineRescueState.Staged)
            return true;

        if (raid.BloodlineRescueStatus != BloodlineRescueState.None)
            return false;

        if (TryPrepareBloodlineRescueMap(raid, BloodlineRescuePath)
            || TryPrepareBloodlineRescueMap(raid, ShuttlePath))
            return true;

        raid.BloodlineRescueStatus = BloodlineRescueState.Fallback;
        return false;
    }

    private bool TryPrepareBloodlineRescueMap(AutonomousRaidComponent raid, ResPath path)
    {
        var home = _map.CreateMap(out var mapId);
        var prepared = false;
        try
        {
            var options = DeserializationOptions.Default with { InitializeMaps = true };
            if (!_mapLoader.TryLoadGrid(mapId, path, out var loaded, options))
                return false;

            var (shuttle, grid) = loaded.Value;
            if (!TryComp(shuttle, out ShuttleComponent? flight) || !flight.Enabled
                || !TryFindShuttleEquipment(shuttle, out var console, out _)
                || !TryFindSpawnTiles((shuttle, grid), console, out var tiles))
                return false;

            tiles.RemoveAll(coords => !_map.TryGetTileRef(shuttle, grid, coords, out var tile) || _turfs.IsSpace(tile));
            if (tiles.Count < raid.Members.Count)
                return false;

            var staging = SelectStagingTiles(tiles, raid.Members.Count);
            ConfigureHome(home, mapId);
            raid.BloodlineRescueShuttle = shuttle;
            raid.BloodlineRescueConsole = console;
            raid.BloodlineRescueHome = home;
            raid.BloodlineRescueHarbor = Transform(shuttle).Coordinates;
            raid.BloodlineRescueStaging.Clear();
            raid.BloodlineRescueStaging.AddRange(staging);
            raid.BloodlineRescueStatus = BloodlineRescueState.Staged;
            prepared = true;
            return true;
        }
        finally
        {
            if (!prepared)
                _map.DeleteMap(mapId);
        }
    }

    private void StartBloodlineRescue(AutonomousRaidComponent raid, TimeSpan now)
    {
        if (raid.Mission.Kind != RaidMission.Bloodline || !PrepareBloodlineRescue(raid)
            || raid.BloodlineRescueShuttle is not { } shuttle || raid.BloodlineRescueConsole is not { } console
            || !TryComp(shuttle, out ShuttleComponent? flight) || !flight.Enabled
            || TerminatingOrDeleted(raid.StationGrid) || TerminatingOrDeleted(console)
            || !this.IsPowered(console, EntityManager) || !_shuttles.CanFTL(shuttle, out _)
            || !_shuttles.CanFTLTo(shuttle, Transform(raid.StationGrid).MapID, console))
        {
            raid.BloodlineRescueStatus = BloodlineRescueState.Fallback;
            return;
        }

        raid.BloodlineRescueStatus = BloodlineRescueState.Inbound;
        raid.BloodlineRescueDeadline = now + MaximumFlightWait;
        _shuttles.FTLToDock(shuttle, flight, raid.StationGrid);
        if (!HasComp<FTLComponent>(shuttle))
        {
            raid.BloodlineRescueStatus = BloodlineRescueState.Fallback;
            return;
        }

        raid.PhaseUntil = raid.BloodlineRescueDeadline;
    }

    private bool HandleBloodlineRescueArrival(AutonomousRaidComponent raid, ref FTLCompletedEvent ev, TimeSpan now)
    {
        if (raid.Mission.Kind != RaidMission.Bloodline || raid.BloodlineRescueShuttle != ev.Entity
            || raid.Shuttle == ev.Entity && raid.BloodlineRescueStatus == BloodlineRescueState.Arrived)
            return false;

        if (raid.BloodlineRescueStatus != BloodlineRescueState.Inbound || raid.Phase != RaidPhase.Extracting
            || raid.BloodlineRescueConsole is not { } console || raid.BloodlineRescueHarbor is not { } harbor
            || !TryComp(raid.StationGrid, out TransformComponent? station) || ev.MapUid != station.MapUid
            || !TryComp(ev.Entity, out MapGridComponent? grid) || TerminatingOrDeleted(console))
        {
            if (raid.BloodlineRescueStatus != BloodlineRescueState.Returning)
                FailBloodlinePickup(raid, now);
            return true;
        }

        var staging = raid.BloodlineRescueStaging;
        if (staging.Count < raid.Members.Count)
        {
            FailBloodlinePickup(raid, now);
            return true;
        }

        foreach (var coordinates in staging)
        {
            if (!_map.TryGetTileRef(ev.Entity, grid, coordinates, out var tile) || _turfs.IsSpace(tile))
            {
                FailBloodlinePickup(raid, now);
                return true;
            }
        }

        ReleaseFlightSeating(raid, now);
        raid.BloodlineOriginalShuttle = raid.Shuttle;
        raid.BloodlineOriginalConsole = raid.Console;
        raid.BloodlineOriginalHarbor = raid.SafeHarbor;
        raid.Shuttle = ev.Entity;
        raid.Console = console;
        raid.SafeHarbor = harbor;
        raid.Rendezvous = staging[0];
        raid.SupplyPosition = staging[0];
        raid.BloodlineRescueStatus = BloodlineRescueState.Arrived;
        raid.PhaseUntil = now + ExtractionWindow;
        raid.Pilot = null;
        for (var i = 0; i < raid.Members.Count; i++)
        {
            if (!TryComp(raid.Members[i], out AutonomousRaiderComponent? state))
                continue;

            state.StagingPosition = staging[i];
            state.NextDecision = now;
            ResetRoute(state);
        }

        InvalidateBoardingRoute(raid);
        AssignCrew(raid);
        return true;
    }

    private void FailBloodlinePickup(AutonomousRaidComponent raid, TimeSpan now)
    {
        raid.BloodlineRescueStatus = BloodlineRescueState.Fallback;
        if (raid.Phase == RaidPhase.Extracting)
            raid.PhaseUntil = now + ExtractionWindow;
        InvalidateBoardingRoute(raid);
    }

    private bool BloodlineGridClear(AutonomousRaidComponent raid, EntityUid grid, EntityUid? map = null)
    {
        foreach (var member in raid.Members)
        {
            if (!TerminatingOrDeleted(member) && TryComp(member, out TransformComponent? xform)
                && (xform.GridUid == grid || map != null && xform.MapUid == map))
                return false;
        }

        var players = EntityQueryEnumerator<ActorComponent, TransformComponent>();
        while (players.MoveNext(out _, out _, out var actor))
        {
            if (actor.GridUid == grid || map != null && actor.MapUid == map)
                return false;
        }

        return true;
    }

    private void MaintainBloodlineRescue(AutonomousRaidComponent raid, TimeSpan now)
    {
        if (raid.Mission.Kind != RaidMission.Bloodline || now < raid.NextBloodlineRescueCheck)
            return;

        raid.NextBloodlineRescueCheck = now + TimeSpan.FromSeconds(2);
        if (WaitingForBloodlineRescue(raid))
        {
            if (raid.Phase == RaidPhase.Finished || now >= raid.BloodlineRescueDeadline
                || raid.BloodlineRescueShuttle is not { } pending || TerminatingOrDeleted(pending)
                || !HasComp<FTLComponent>(pending))
                FailBloodlinePickup(raid, now);
            else
                return;
        }

        if (raid.BloodlineRescueStatus == BloodlineRescueState.Arrived)
        {
            ReturnOriginalBloodlineShuttle(raid);
            return;
        }

        if (raid.Phase == RaidPhase.Finished && raid.BloodlineRescueStatus == BloodlineRescueState.Staged)
            raid.BloodlineRescueStatus = BloodlineRescueState.Fallback;

        if (raid.BloodlineRescueStatus is not (BloodlineRescueState.Fallback or BloodlineRescueState.Returning)
            || raid.BloodlineRescueHome is not { } home || TerminatingOrDeleted(home))
            return;

        if (raid.BloodlineRescueShuttle is not { } rescue || TerminatingOrDeleted(rescue))
        {
            if (BloodlineGridClear(raid, EntityUid.Invalid, home))
                CleanupUnusedBloodlineHome(raid, home);
            return;
        }

        if (HasComp<FTLComponent>(rescue))
            return;

        if (Transform(rescue).MapUid == home)
        {
            if (BloodlineGridClear(raid, rescue, home))
                CleanupUnusedBloodlineHome(raid, home);
            return;
        }

        if (raid.BloodlineRescueHarbor is not { } harbor || raid.BloodlineRescueConsole is not { } console
            || !TryComp(rescue, out ShuttleComponent? shuttle) || !BloodlineGridClear(raid, rescue)
            || TerminatingOrDeleted(console) || !this.IsPowered(console, EntityManager)
            || !_shuttles.CanFTL(rescue, out _) || !_shuttles.CanFTLTo(rescue, Transform(home).MapID, console))
            return;

        _shuttles.FTLToCoordinates(rescue, shuttle, harbor, Angle.Zero);
        if (HasComp<FTLComponent>(rescue))
            raid.BloodlineRescueStatus = BloodlineRescueState.Returning;
    }

    private void CleanupUnusedBloodlineHome(AutonomousRaidComponent raid, EntityUid home)
    {
        var mapId = Transform(home).MapID;
        raid.BloodlineRescueStatus = BloodlineRescueState.Cleaned;
        raid.BloodlineRescueHome = null;
        raid.BloodlineRescueShuttle = null;
        raid.BloodlineRescueConsole = null;
        raid.BloodlineRescueStaging.Clear();
        _map.DeleteMap(mapId);
    }

    private void ReturnOriginalBloodlineShuttle(AutonomousRaidComponent raid)
    {
        if (raid.BloodlineOriginalShuttle is not { } original || TerminatingOrDeleted(original))
            return;

        if (raid.BloodlineOriginalHarbor is not { } harbor || raid.BloodlineOriginalConsole is not { } console
            || TerminatingOrDeleted(harbor.EntityId) || TerminatingOrDeleted(console)
            || HasComp<FTLComponent>(original) || !BloodlineGridClear(raid, original)
            || !TryComp(original, out ShuttleComponent? shuttle))
            return;

        var destination = Transform(harbor.EntityId).MapID;
        if (destination == Transform(original).MapID)
        {
            raid.BloodlineOriginalShuttle = null;
            return;
        }

        if (!this.IsPowered(console, EntityManager) || !_shuttles.CanFTL(original, out _)
            || !_shuttles.CanFTLTo(original, destination, console))
            return;

        _shuttles.FTLToCoordinates(original, shuttle, harbor, Angle.Zero);
    }
}
