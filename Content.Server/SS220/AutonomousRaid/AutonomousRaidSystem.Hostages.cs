// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Cuffs;
using Content.Shared.Cuffs.Components;
using Content.Shared.DoAfter;
using Content.Shared.Hands.Components;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.SS220.AutonomousRaid;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private SharedCuffableSystem _hostageCuffs = default!;
    [Dependency] private SharedDoAfterSystem _hostageDoAfter = default!;

    private static readonly EntProtoId RaidRestraints = "Handcuffs";
    private static readonly TimeSpan CaptiveAttemptWindow = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan CaptiveHoldWindow = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CaptiveReleaseWindow = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan CaptiveCooldown = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan CaptiveFailedRetry = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CaptiveTargetRetry = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CaptiveRecaptureDelay = TimeSpan.FromSeconds(90);
    private const float CaptiveAcquisitionRange = 6f;
    private const float CaptivePlayerPriority = 116f;
    private const float CaptiveNpcPriority = 106f;
    private static readonly TimeSpan CaptiveGrace = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CaptiveResolutionWindow = TimeSpan.FromSeconds(6);

    private void CleanupRaidHostages(AutonomousRaidComponent component)
    {
        CancelHostageCapture(component);
        ClearHostageState(component, _time.CurTime, false);
        ClearHostageGrace(component);
    }

    private void ProvisionHostageRestraints(AutonomousRaidComponent raid)
    {
        if (raid.Mission.Kind is not (RaidMission.Assault or RaidMission.Nuclear or RaidMission.Bloodline))
            return;

        foreach (var member in raid.Members)
        {
            if (!TryComp(member, out AutonomousRaiderComponent? state) || !IsOperative(member)
                || !HasComp<PullerComponent>(member))
                continue;

            Entity<AutonomousRaiderComponent> npc = (member, state);
            if (TryFindHostageRestraints(npc, out _))
                continue;

            var cuffs = Spawn(RaidRestraints, Transform(member).Coordinates);
            if (!TryStow(npc, cuffs)
                && !_inventory.TryEquip(npc, cuffs, "pocket1", silent: true)
                && !_inventory.TryEquip(npc, cuffs, "pocket2", silent: true))
            {
                QueueDel(cuffs);
                continue;
            }

            state.HostageKit = cuffs;
            ReadInventory(npc);
        }
    }

    private bool TryFindHostageRestraints(Entity<AutonomousRaiderComponent> npc, out EntityUid restraints)
    {
        if (npc.Comp.HostageKit is { } cached && CanUseHostageRestraints(npc, cached))
        {
            restraints = cached;
            return true;
        }

        npc.Comp.HostageKit = null;
        foreach (var item in npc.Comp.Inventory)
        {
            if (!CanUseHostageRestraints(npc, item))
                continue;

            restraints = item;
            npc.Comp.HostageKit = item;
            return true;
        }

        restraints = default;
        return false;
    }

    private bool CanUseHostageRestraints(EntityUid guard, EntityUid item)
    {
        return TryComp(item, out HandcuffComponent? cuffs) && !cuffs.Used && !cuffs.Removing
            && IsPersonalItem(guard, item);
    }

    private bool HasRaidCuff(EntityUid target, EntityUid restraints)
    {
        if (TerminatingOrDeleted(restraints) || !TryComp(target, out CuffableComponent? cuffable)
            || !_hostageCuffs.TryGetAllCuffs((target, cuffable), out var cuffs))
            return false;

        foreach (var cuff in cuffs)
        {
            if (cuff == restraints)
                return true;
        }

        return false;
    }

    private bool IsProtectedHostage(EntityUid target)
    {
        if (TerminatingOrDeleted(target) || !TryComp(target, out AutonomousRaidCaptiveComponent? captive)
            || !TryComp(captive.Raid, out AutonomousRaidComponent? raid))
            return false;

        if (raid.HostageGraceTarget == target && _time.CurTime < raid.HostageGraceUntil)
            return true;

        if (raid.HostageCaptive != target || raid.HostageCustodian != captive.Custodian
            || raid.HostageCuffs != captive.Restraints || raid.Halted || !IsOperative(captive.Custodian))
            return false;

        if (raid.HostageStatus == RaidHostageStatus.Apprehending)
            return _time.CurTime < raid.HostageDeadline;

        return raid.HostageStatus is RaidHostageStatus.Holding or RaidHostageStatus.Releasing
            && HasRaidCuff(target, captive.Restraints);
    }

    private bool CanCaptureHostage(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, EntityUid target)
    {
        if (target == npc.Owner || TerminatingOrDeleted(target)
            || target == raid.HostageLastCaptive && _time.CurTime < raid.HostageLastTargetRetry
            || HasComp<AutonomousRaiderComponent>(target) || IsNuclearDiskDefender(raid, target)
            || TryComp(target, out AutonomousRaidCaptiveComponent? reservation)
                && (reservation.Raid != npc.Comp.Raid || reservation.Custodian != npc.Owner)
            || !_mobState.IsAlive(target) || !IsOnAssaultStation(raid, target)
            || _factions.IsEntityFriendly(npc.Owner, target)
            || !HasComp<ActorComponent>(target) && !_standing.IsDown(target)
            || !TryComp(target, out CuffableComponent? cuffable) || !TryComp(target, out HandsComponent? hands)
            || hands.Count is < 1 or > 2 || !HasComp<PullableComponent>(target) || _pulling.IsPulled(target)
            || _hostageCuffs.TryGetAllCuffs((target, cuffable), out _))
            return false;

        return raid.Mission.Kind is RaidMission.Assault or RaidMission.Bloodline
            ? IsAssaultOpponent(raid, target)
            : npc.Comp.Hostile == target || raid.HostageCaptive == target && raid.HostageCustodian == npc.Owner;
    }

    private void ScoreHostageOrder(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, TimeSpan now, ref RaidOrder order)
    {
        if (npc.Comp.NeedsAir)
            return;

        if (raid.HostageCustodian == npc.Owner && raid.HostageResumeTarget is { } resumed && now < raid.HostageResumeUntil
            && CanResumeHostageCombat(npc.Owner, raid, resumed))
        {
            if (order.Score < 96f && npc.Comp.Observations.TryGetValue(resumed, out var seen)
                && now - seen.SeenAt <= TimeSpan.FromSeconds(3) && CanSee(npc, resumed, SightRange))
            {
                var position = ContactPosition(Transform(resumed));
                RememberVisibleContact(npc.Comp, resumed, position, now);
                Consider(ref order, new RaidOrder(RaidIntent.Fight, 96f, position, resumed));
            }

            return;
        }

        if (raid.HostageStatus != RaidHostageStatus.None && raid.HostageCaptive is { } captive)
        {
            if (raid.HostageCustodian != npc.Owner || raid.HostageCuffs is not { } activeCuffs
                || TerminatingOrDeleted(captive) || !_mobState.IsAlive(captive))
                return;

            var position = npc.Comp.Destination;
            if (CanSee(npc, captive, SightRange))
                position = Transform(captive).Coordinates;

            if (position == null)
                return;

            Consider(ref order, new RaidOrder(RaidIntent.Captive, CaptivePlayerPriority, position, captive, activeCuffs));
            return;
        }

        if (raid.Phase != RaidPhase.Active || now < raid.HostageRetryAfter
            || raid.Mission.Kind == RaidMission.Bloodline && raid.BloodlineWindowComplete
            || raid.Mission.Kind is not (RaidMission.Assault or RaidMission.Nuclear or RaidMission.Bloodline)
            || raid.Mission.Kind == RaidMission.Nuclear && (raid.MissionActor == npc.Owner || raid.Payload != null)
            || now < npc.Comp.HostageKitRetryAfter || npc.Comp.VisibleHostiles.Count == 0 || npc.Comp.PerformingEva || npc.Comp.CasualtyPatient != null
            || !IsOnAssaultStation(raid, npc.Owner) || _pulling.IsPulling(npc)
            || !CanStartAction(npc) || !TryFindHostageRestraints(npc, out var restraints))
            return;

        foreach (var candidate in npc.Comp.VisibleHostiles)
        {
            if (!CanCaptureHostage(npc, raid, candidate)
                || !npc.Comp.Observations.TryGetValue(candidate, out var seen)
                || npc.Comp.FailedTarget == candidate && now < npc.Comp.RetryTargetAfter
                || !xform.Coordinates.TryDistance(EntityManager, seen.Position, out var distance)
                || distance > CaptiveAcquisitionRange)
                continue;

            var priority = HasComp<ActorComponent>(candidate) ? CaptivePlayerPriority : CaptiveNpcPriority;
            Consider(ref order, new RaidOrder(RaidIntent.Captive, priority - distance * .5f, seen.Position, candidate, restraints));
        }
    }

    private void UpdateHostageState(Entity<AutonomousRaidComponent> raid, TimeSpan now)
    {
        var state = raid.Comp;
        if (state.HostageGraceTarget != null && now >= state.HostageGraceUntil)
            ClearHostageGrace(state);
        if (state.HostageResumeTarget != null && (now >= state.HostageResumeUntil || state.Phase != RaidPhase.Active
            || state.Mission.Kind == RaidMission.Bloodline && state.BloodlineWindowComplete))
            state.HostageResumeTarget = null;

        if (state.HostageStatus == RaidHostageStatus.None)
            return;

        var missionWindowClosed = state.Mission.Kind == RaidMission.Bloodline && state.BloodlineWindowComplete;
        if (missionWindowClosed && state.HostageStatus == RaidHostageStatus.Releasing)
            state.HostageResolution = RaidHostageResolution.Preserve;

        if (state.HostageCaptive is not { } target || state.HostageCustodian is not { } guard
            || state.HostageCuffs is not { } restraints || !IsOperative(guard)
            || !TryComp(guard, out AutonomousRaiderComponent? owner) || owner.Raid != raid.Owner
            || TerminatingOrDeleted(target) || !_mobState.IsAlive(target)
            || state.Halted || state.Phase is not (RaidPhase.Active or RaidPhase.Extracting)
            || !IsOnAssaultStation(state, target) || !IsOnAssaultStation(state, guard)
            || owner.Intent != RaidIntent.Captive)
        {
            ReleaseHostageState(state);
            return;
        }

        var attached = HasRaidCuff(target, restraints);
        if (state.HostageStatus == RaidHostageStatus.Apprehending)
        {
            if (attached)
            {
                if (!TryComp(target, out CuffableComponent? cuffable)
                    || !_hostageCuffs.IsCuffed((target, cuffable)))
                {
                    BeginHostageRelease(state, now);
                    return;
                }

                var captive = EnsureComp<AutonomousRaidCaptiveComponent>(target);
                captive.Raid = raid.Owner;
                captive.Custodian = guard;
                captive.Restraints = restraints;

                state.HostageStatus = RaidHostageStatus.Holding;
                state.HostageCapturedCount++;
                if (HasComp<ActorComponent>(target))
                    state.HostagePlayerCapturedCount++;

                state.HostageDeadline = now + CaptiveHoldWindow;
                state.HostagePullDeadline = now + TimeSpan.FromSeconds(3);
                state.HostagePullEstablished = false;

                if (state.Phase == RaidPhase.Extracting || missionWindowClosed)
                    BeginHostageRelease(state, now);
                else if (HasComp<ActorComponent>(target))
                    OpenCaptiveDialogue(target, captive, state, now);
            }
            else if (now >= state.HostageDeadline || state.Phase != RaidPhase.Active || missionWindowClosed)
                ReleaseHostageState(state);

            return;
        }

        if (!attached)
        {
            ClearHostageState(state, now, state.HostageStatus == RaidHostageStatus.Releasing);
            return;
        }

        if (state.HostageStatus == RaidHostageStatus.Holding)
        {
            var pulling = CompOrNull<PullerComponent>(guard)?.Pulling == target;
            if (pulling)
                state.HostagePullEstablished = true;
            else if (state.HostagePullEstablished || now >= state.HostagePullDeadline)
            {
                ReleaseHostageState(state);
                return;
            }

            if (state.Phase == RaidPhase.Extracting || missionWindowClosed
                || state.Mission.Kind == RaidMission.Nuclear && state.Payload != null)
                BeginHostageRelease(state, now);
            else if (now >= state.HostageDeadline)
            {
                var resolution = state.Mission.Kind is (RaidMission.Assault or RaidMission.Bloodline)
                    && _random.Prob(.5f) ? RaidHostageResolution.Attack : RaidHostageResolution.Preserve;
                BeginHostageRelease(state, now, resolution);
            }
        }
        else if (now >= state.HostageDeadline)
            ClearHostageState(state, now, false);
    }

    private void RunHostageTask(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TimeSpan now)
    {
        if (npc.Comp.Tool is not { } restraints || npc.Comp.Target is not { } target
            || TerminatingOrDeleted(target))
            return;

        if (raid.HostageStatus == RaidHostageStatus.None)
        {
            if (raid.Phase != RaidPhase.Active || now < raid.HostageRetryAfter
                || raid.Mission.Kind == RaidMission.Bloodline && raid.BloodlineWindowComplete
                || npc.Comp.NeedsAir || npc.Comp.CasualtyPatient != null || _pulling.IsPulling(npc)
                || raid.Mission.Kind == RaidMission.Nuclear && (raid.MissionActor == npc.Owner || raid.Payload != null)
                || !CanCaptureHostage(npc, raid, target) || !IsOnAssaultStation(raid, npc.Owner)
                || !IsPersonalItem(npc, restraints) || !CanSee(npc, target, CaptiveAcquisitionRange)
                || !CanStartAction(npc))
            {
                npc.Comp.NextDecision = now;
                return;
            }

            if (!TryPrepareCombatHand(npc, restraints))
            {
                npc.Comp.HostageKitRetryAfter = now + CaptiveTargetRetry;
                npc.Comp.NextDecision = now;
                return;
            }

            raid.HostageCustodian = npc.Owner;
            raid.HostageCuffs = restraints;
            raid.HostageCaptive = target;
            raid.HostageAttemptCount++;
            if (HasComp<ActorComponent>(target))
                raid.HostagePlayerAttemptCount++;

            raid.HostageStatus = RaidHostageStatus.Apprehending;
            raid.HostageResolution = RaidHostageResolution.None;
            raid.HostageDeadline = now + CaptiveAttemptWindow;

            var reservation = EnsureComp<AutonomousRaidCaptiveComponent>(target);
            reservation.Raid = npc.Comp.Raid;
            reservation.Custodian = npc.Owner;
            reservation.Restraints = restraints;
        }
        else if (raid.HostageCustodian != npc.Owner || raid.HostageCaptive != target || raid.HostageCuffs != restraints)
        {
            npc.Comp.NextDecision = now;
            return;
        }

        if (raid.HostageStatus == RaidHostageStatus.Releasing)
        {
            if (ApproachVisibleHostage(npc, raid, target))
                return;

            StopMoving(npc);
            TryReleaseNativeCuffs(npc, target, restraints, now);
            return;
        }

        if (raid.HostageStatus == RaidHostageStatus.Holding)
        {
            if (!raid.HostagePullEstablished && ApproachVisibleHostage(npc, raid, target))
                return;

            StopMoving(npc);
            if (!raid.HostagePullEstablished && HasRaidCuff(target, restraints)
                && !_pulling.IsPulled(target) && !_pulling.IsPulling(npc)
                && now >= npc.Comp.NextAction && CanStartAction(npc))
            {
                npc.Comp.NextAction = now + TimeSpan.FromSeconds(.35);
                if (TryFreeCombatHand(npc, null) && _pulling.TryStartPull(npc, target))
                    raid.HostagePullEstablished = true;
            }

            return;
        }

        if (HasRaidCuff(target, restraints))
        {
            StopMoving(npc);
            return;
        }

        if (!CanCaptureHostage(npc, raid, target) || !CanSee(npc, target, SightRange))
        {
            ReleaseHostageState(raid);
            npc.Comp.NextDecision = now;
            return;
        }

        if (TryGetCaptureAction(npc, target, restraints, out _))
        {
            StopMoving(npc);
            return;
        }

        if (ApproachVisibleHostage(npc, raid, target))
            return;

        StopMoving(npc);
        if (now < npc.Comp.NextAction || !CanStartAction(npc))
            return;

        npc.Comp.NextAction = now + TimeSpan.FromSeconds(1);
        if (!TryPrepareCombatHand(npc, restraints) || !_hostageCuffs.TryCuffing(npc, target, restraints)
            || !HasRaidCuff(target, restraints) && !TryGetCaptureAction(npc, target, restraints, out _))
        {
            ReleaseHostageState(raid);
            return;
        }

        if (HasComp<ActorComponent>(target))
            raid.HostagePlayerCuffStarts++;
    }

    private bool ApproachVisibleHostage(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, EntityUid target)
    {
        if (_interaction.InRangeUnobstructed(npc.Owner, target, 1f))
            return false;

        if (CanSee(npc, target, SightRange))
            TryMoveTo(npc, raid, ContactPosition(Transform(target)), .75f, target, 1f);
        else
            StopMoving(npc);

        return true;
    }

    private void BeginHostageRelease(AutonomousRaidComponent raid, TimeSpan now,
        RaidHostageResolution resolution = RaidHostageResolution.Preserve)
    {
        if (raid.HostageStatus == RaidHostageStatus.Releasing)
            return;

        StopHostagePull(raid);
        CloseCaptiveDialogue(raid);
        raid.HostageStatus = RaidHostageStatus.Releasing;
        raid.HostageResolution = resolution;
        raid.HostageDeadline = now + CaptiveReleaseWindow;
    }

    private void TryReleaseNativeCuffs(Entity<AutonomousRaiderComponent> npc, EntityUid target, EntityUid restraints, TimeSpan now)
    {
        if (!HasRaidCuff(target, restraints) || now < npc.Comp.NextAction || !CanStartAction(npc)
            || !TryComp(target, out CuffableComponent? cuffable) || !TryComp(restraints, out HandcuffComponent? cuff)
            || !_interaction.InRangeUnobstructed(npc.Owner, target, 1.1f))
            return;

        if (!TryFreeCombatHand(npc, null) || !SelectFreeRaidHand(npc))
            return;

        npc.Comp.NextAction = now + TimeSpan.FromSeconds(1);
        _hostageCuffs.TryUncuff((target, cuffable), npc, (restraints, cuff));
    }

    private void StopHostagePull(AutonomousRaidComponent raid)
    {
        if (raid.HostageCustodian is { } guard && raid.HostageCaptive is { } captive
            && CompOrNull<PullerComponent>(guard)?.Pulling == captive
            && TryComp(captive, out PullableComponent? pullable))
            _pulling.TryStopPull(captive, pullable, guard);

        raid.HostagePullEstablished = false;
    }

    private bool TryGetCaptureAction(EntityUid guard, EntityUid target, EntityUid restraints, out DoAfterId pending)
    {
        pending = default;
        if (!TryComp(guard, out DoAfterComponent? component))
            return false;

        foreach (var action in component.DoAfters.Values)
        {
            if (action.Args.Event is not AddCuffDoAfterEvent || action.Args.Target != target
                || action.Args.Used != restraints || !_hostageDoAfter.IsRunning(action.Id, component))
                continue;

            pending = action.Id;
            return true;
        }

        return false;
    }

    private void CancelHostageCapture(AutonomousRaidComponent raid)
    {
        if (raid.HostageStatus == RaidHostageStatus.Apprehending && raid.HostageCustodian is { } guard
            && raid.HostageCaptive is { } target && raid.HostageCuffs is { } restraints
            && TryGetCaptureAction(guard, target, restraints, out var pending))
            _hostageDoAfter.Cancel(pending);
    }

    private void ReleaseHostageState(AutonomousRaidComponent raid)
    {
        raid.HostageResumeTarget = null;
        if (raid.HostageStatus == RaidHostageStatus.None)
            return;

        var now = _time.CurTime;
        raid.HostageResolution = RaidHostageResolution.Preserve;
        CancelHostageCapture(raid);
        StopHostagePull(raid);
        if (raid.HostageCustodian is { } guard && IsOperative(guard)
            && TryComp(guard, out AutonomousRaiderComponent? state)
            && raid.HostageCaptive is { } target && raid.HostageCuffs is { } restraints)
        {
            state.NextAction = now;
            TryReleaseNativeCuffs((guard, state), target, restraints, now);
        }

        ClearHostageState(raid, now, false);
    }

    private bool CanResumeHostageCombat(EntityUid guard, AutonomousRaidComponent raid, EntityUid target)
    {
        return raid.Phase == RaidPhase.Active && !raid.Halted && IsOperative(guard)
            && !(raid.Mission.Kind == RaidMission.Bloodline && raid.BloodlineWindowComplete)
            && IsAssaultOpponent(raid, target) && !IsProtectedHostage(target)
            && !_factions.IsEntityFriendly(guard, target);
    }

    private void ClearHostageGrace(AutonomousRaidComponent raid)
    {
        if (raid.HostageGraceTarget is { } target && !TerminatingOrDeleted(target)
            && TryComp(target, out AutonomousRaidCaptiveComponent? marker)
            && marker.Custodian == raid.HostageCustodian && marker.Restraints == raid.HostageCuffs)
            RemComp<AutonomousRaidCaptiveComponent>(target);

        raid.HostageGraceTarget = null;
        raid.HostageGraceUntil = TimeSpan.Zero;
    }

    private void ClearHostageState(AutonomousRaidComponent raid, TimeSpan now, bool nativeReleased)
    {
        CloseCaptiveDialogue(raid);
        StopHostagePull(raid);

        if (raid.HostageCaptive is { } captive)
        {
            var wasCaptured = raid.HostageStatus is RaidHostageStatus.Holding or RaidHostageStatus.Releasing;
            var alive = !TerminatingOrDeleted(captive) && _mobState.IsAlive(captive);
            var attack = wasCaptured && alive && nativeReleased && raid.HostageResolution == RaidHostageResolution.Attack
                && raid.HostageCustodian is { } guard && CanResumeHostageCombat(guard, raid, captive);
            if (!TerminatingOrDeleted(captive) && TryComp(captive, out AutonomousRaidCaptiveComponent? marker)
                && marker.Custodian == raid.HostageCustodian && marker.Restraints == raid.HostageCuffs)
            {
                if (wasCaptured && nativeReleased && !attack && alive)
                {
                    ClearHostageGrace(raid);
                    raid.HostageGraceTarget = captive;
                    raid.HostageGraceUntil = now + CaptiveGrace;
                }
                else
                    RemComp<AutonomousRaidCaptiveComponent>(captive);
            }

            if (wasCaptured)
            {
                if (attack)
                {
                    raid.HostageLastResolution = RaidHostageResolution.Attack;
                    raid.HostageAttackSelectedCount++;
                    raid.HostageResumeTarget = captive;
                    raid.HostageResumeUntil = now + CaptiveResolutionWindow;
                }
                else if (nativeReleased && alive)
                {
                    raid.HostageLastResolution = RaidHostageResolution.Preserve;
                    raid.HostagePreservedCount++;
                }
                else
                {
                    raid.HostageLastResolution = RaidHostageResolution.Lost;
                    raid.HostageLostCount++;
                }
            }

            raid.HostageLastCaptive = captive;
            raid.HostageLastTargetRetry = now + (wasCaptured ? CaptiveRecaptureDelay : CaptiveTargetRetry);
            raid.HostageRetryAfter = now + (wasCaptured ? CaptiveCooldown : CaptiveFailedRetry);
        }

        if (TryComp(raid.HostageCustodian, out AutonomousRaiderComponent? owner))
            owner.NextDecision = now;

        raid.HostageCaptive = null;
        raid.HostageStatus = RaidHostageStatus.None;
        raid.HostageResolution = RaidHostageResolution.None;
        raid.HostageDeadline = TimeSpan.Zero;
        raid.HostagePullDeadline = TimeSpan.Zero;
    }
}
