// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Text;
using Content.Server.NPC.Components;
using Content.Server.NPC.HTN;
using Content.Shared.Buckle.Components;
using Content.Shared.NPC;
using Robust.Shared.Console;
using Robust.Server.GameObjects;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private TimeSpan _diagnosticsUntil;
    private TimeSpan _nextDiagnostics;

    internal void WriteRaidStatus(IConsoleShell shell)
    {
        var report = GetRaidDiagnostics();
        shell.WriteLine(report);
    }

    internal void TraceRaidStatus(int seconds)
    {
        _diagnosticsUntil = _time.CurTime + TimeSpan.FromSeconds(seconds);
        _nextDiagnostics = _time.CurTime;
    }

    private void UpdateRaidDiagnostics(TimeSpan now)
    {
        if (now < _nextDiagnostics)
            return;

        var detailed = now < _diagnosticsUntil;
        _nextDiagnostics = now + TimeSpan.FromSeconds(detailed ? 15 : 30);
        var report = GetRaidDiagnostics(detailed, activeOnly: true);
        if (report.Length != 0)
            Log.Info(report);
    }

    private string GetRaidDiagnostics(bool includeMembers = true, bool activeOnly = false)
    {
        var report = new StringBuilder();
        var raids = EntityQueryEnumerator<AutonomousRaidComponent>();
        while (raids.MoveNext(out var owner, out var raid))
        {
            if (activeOnly && raid.Phase == RaidPhase.Finished)
                continue;

            var alive = 0;
            var recovering = 0;
            var recoveries = 0;
            var shots = 0;
            var armed = 0;
            var offGrid = 0;
            var ship = 0;
            var station = 0;
            var noPath = 0;
            var pending = 0;
            var moving = 0;
            var buckled = 0;
            var planning = 0;
            var inactive = 0;
            var watchdogRecoveries = 0;
            var dark = 0;
            var lit = 0;
            var accessImprovements = 0;
            foreach (var member in raid.Members)
            {
                if (TerminatingOrDeleted(member) || !TryComp(member, out AutonomousRaiderComponent? operative)
                    || !TryComp(member, out TransformComponent? xform) || !_mobState.IsAlive(member))
                    continue;

                alive++;
                if (TryComp(member, out BuckleComponent? buckle) && buckle.Buckled)
                    buckled++;
                var active = HasComp<ActiveNPCComponent>(member);
                if (!active)
                    inactive++;
                TryComp(member, out HTNComponent? brain);
                if (brain?.Planning == true)
                    planning++;
                if (operative.RecoveringFromFall)
                    recovering++;
                recoveries += operative.RecoveryCount;
                watchdogRecoveries += operative.WatchdogRecoveries;
                accessImprovements += operative.AccessImprovements;
                if (operative.RaidDarkArea)
                    dark++;
                if (operative.RaidLightItem is { } light && TryComp(light, out PointLightComponent? pointLight) && pointLight.Enabled)
                    lit++;
                shots += operative.ShotsAccepted;
                var gun = FindGun((member, operative));
                var rounds = gun is { } held ? _guns.GetAmmoCount(held) : 0;
                if (gun != null)
                    armed++;
                if (xform.GridUid == null)
                    offGrid++;
                if (xform.GridUid == raid.Shuttle)
                    ship++;
                else if (xform.GridUid == raid.StationGrid)
                    station++;

                var navigation = "idle";
                var nodes = 0;
                if (TryComp(member, out NPCSteeringComponent? steering))
                {
                    navigation = steering.Status.ToString();
                    nodes = steering.CurrentPath.Count;
                    if (steering.Status == SteeringStatus.NoPath)
                        noPath++;
                    else if (steering.Status == SteeringStatus.Moving)
                        moving++;
                    if (steering.Pathfind)
                        pending++;
                }

                if (includeMembers)
                    report.AppendLine($"  {member}: {operative.Role} {operative.Intent} grid={xform.GridUid} " +
                        $"nav={navigation} path={nodes} failures={operative.FailedMoves} map={xform.MapUid} eva={operative.PerformingEva} gun={gun} ammo={rounds} doorCooldowns={operative.DoorCooldowns.Count} knownDoors={operative.KnownDoors.Count} pos={xform.Coordinates} target={operative.Target} destination={operative.Destination} issued={operative.IssuedWeapon} activeNpc={active} brainEnabled={brain?.Enabled} planning={brain?.Planning} hasPlan={brain?.Plan != null} flightSeat={operative.FlightSeat} secured={operative.FlightSecuredSeat} darkness={operative.RaidDarkArea} ambient={operative.RaidAmbientLight:F2} light={operative.RaidLightItem} watchdog={operative.WatchdogRecoveries} accessChanges={operative.AccessImprovements}");
            }

            var bombStatus = "unknown";
            var diskInNuke = false;
            EntityUid? bombGrid = null;
            var anchored = false;
            if (raid.Bomb is { } bomb && TryComp(bomb, out Content.Server.Nuke.NukeComponent? nuke)
                && TryComp(bomb, out TransformComponent? bombTransform))
            {
                var status = nuke.Status;
                bombStatus = status.ToString();
                bombGrid = bombTransform.GridUid;
                anchored = bombTransform.Anchored;
                diskInNuke = raid.Payload is { } disk && IsDiskInBomb(bomb, disk);
            }
            var duration = raid.BloodlineDuration == TimeSpan.Zero ? "infinite" : $"{raid.BloodlineDuration.TotalSeconds:F0}s";
            report.AppendLine($"Raid {GetNetEntity(owner)}: phase={raid.Phase} alive={alive}/{raid.Members.Count} " +
                $"ship={ship} station={station} buckled={buckled} seats={raid.FlightSeatCapacity} reserved={raid.FlightSeatsReserved} seated={raid.FlightSeated} dark={dark} lit={lit} watchdog={watchdogRecoveries} inactive={inactive} planning={planning} moving={moving} pending={pending} noPath={noPath} armed={armed} offGrid={offGrid} portal={raid.RoutePortal} routeProbe={raid.BoardingProbe != null} " +
                $"mission={raid.Mission.Kind} payload={raid.Payload} diskInNuke={diskInNuke} nukeStatus={bombStatus} nukeGrid={bombGrid} nukeOnStation={bombGrid == raid.StationGrid} anchored={anchored} arrivedHome={raid.ArrivedHome} nuclearDetonated={raid.NuclearDetonated} nuclearDisk={raid.NuclearDisk} actor={raid.MissionActor} accessTarget={raid.NuclearAccessTarget} accessItem={raid.NuclearAccessItem} accessPos={raid.NuclearAccessPosition} actorProgress={raid.NuclearActorProgressAt.TotalSeconds:F1} actorDistance={raid.NuclearActorDistance:F1} rendezvous={raid.StationRendezvous} " +
                $"objective={raid.ObjectiveAchieved} shots={shots} recovering={recovering} recoveries={recoveries} remainingOpponents={raid.AssaultRemainingOpponents} peakOpponents={raid.AssaultPeakOpponents} damaged={raid.SabotagedCount} accessChanges={accessImprovements} captiveStatus={raid.HostageStatus} captiveResolution={raid.HostageResolution} captiveLast={raid.HostageLastResolution} captured={raid.HostageCapturedCount} preserved={raid.HostagePreservedCount} attackSelected={raid.HostageAttackSelectedCount} captiveLost={raid.HostageLostCount} hostageAttempts={raid.HostageAttemptCount} playerAttempts={raid.HostagePlayerAttemptCount} playerCuffStarts={raid.HostagePlayerCuffStarts} playerCaptures={raid.HostagePlayerCapturedCount} bloodlineDuration={duration} bloodlinePoints={raid.BloodlinePoints:F1} bloodlineDamaged={raid.BloodlineDamagedObjects} bloodlineComplete={raid.BloodlineWindowComplete} rescue={raid.BloodlineRescueStatus} rescueShuttle={raid.BloodlineRescueShuttle} casualtyTransfers={raid.CasualtyTransfers.Count} casualtiesDelivered={raid.CompletedCasualtyTransfers}");
        }

        return report.Length == 0 && !activeOnly ? "No active autonomous raids." : report.ToString();
    }
}
