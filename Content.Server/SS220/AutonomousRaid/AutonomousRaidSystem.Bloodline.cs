// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Damage.Systems;
using Content.Shared.Physics;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Content.Shared.Wieldable.Components;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    internal static bool IsValidBloodlineSeconds(int seconds)
    {
        return seconds == 0 || seconds >= 120;
    }

    private static bool BloodlineMayAct(AutonomousRaidComponent raid, TimeSpan now)
    {
        return raid.Mission.Kind == RaidMission.Bloodline && raid.Phase == RaidPhase.Active
            && !raid.BloodlineWindowClosed && (raid.BloodlineEndsAt is { } end ? now < end : raid.BloodlineDuration == TimeSpan.Zero);
    }

    private static void StartBloodlineWindow(AutonomousRaidComponent raid, TimeSpan now)
    {
        if (raid.BloodlineDuration == TimeSpan.Zero)
        {
            raid.BloodlineEndsAt = null;
            raid.PhaseUntil = TimeSpan.MaxValue;
            return;
        }

        if (raid.BloodlineDuration < TimeSpan.FromSeconds(120))
            raid.BloodlineDuration = TimeSpan.FromSeconds(120);

        var available = TimeSpan.MaxValue - now;
        raid.PhaseUntil = now + (raid.BloodlineDuration > available ? available : raid.BloodlineDuration);
        raid.BloodlineEndsAt = raid.PhaseUntil;
    }

    internal bool TryRecallBloodline(NetEntity? requested, out NetEntity recalled, out LocId error)
    {
        recalled = default;
        error = "autonomous-raid-recall-no-match";
        AutonomousRaidComponent? selected = null;
        var query = EntityQueryEnumerator<AutonomousRaidComponent>();
        while (query.MoveNext(out var uid, out var raid))
        {
            if (raid.Phase != RaidPhase.Active || raid.Mission.Kind != RaidMission.Bloodline
                || raid.Halted || requested is { } id && GetNetEntity(uid) != id)
                continue;

            if (selected != null)
            {
                error = "autonomous-raid-recall-ambiguous";
                return false;
            }

            selected = raid;
            recalled = GetNetEntity(uid);
        }

        if (selected == null)
            return false;

        var now = _time.CurTime;
        selected.BloodlineEndsAt = now;
        BeginExtraction(selected, now);
        return true;
    }

    private bool IsBloodlineTarget(EntityUid target)
    {
        return IsBreakableRaidStructure(target);
    }

    private RaidOrder FindBloodlineOrder(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, TimeSpan now)
    {
        var order = default(RaidOrder);
        if (!BloodlineMayAct(raid, now) || !IsOnAssaultStation(raid, npc.Owner) || npc.Comp.VisibleHostiles.Count != 0)
            return order;

        foreach (var (target, observed) in npc.Comp.Observations)
        {
            if (now - observed.SeenAt > TimeSpan.FromSeconds(10)
                || target == npc.Comp.FailedTarget && now < npc.Comp.RetryTargetAfter
                || !IsBloodlineTarget(target)
                || !IsOnAssaultStation(raid, target) || observed.Position.EntityId != xform.GridUid
                || IsRaidWaypointBlocked(npc.Comp, observed.Position)
                || !xform.Coordinates.TryDistance(EntityManager, observed.Position, out var distance) || distance > 18f)
                continue;

            var score = ScoreRaidStructure(GetRaidStructureKind(target), distance);
            ConsiderSquadTask(npc, raid, now, ref order, new RaidOrder(RaidIntent.Use, score, observed.Position, target));
        }

        return order;
    }

    private void RunBloodlineAction(Entity<AutonomousRaiderComponent> npc, Entity<AutonomousRaidComponent> raid, EntityUid target)
    {
        var now = _time.CurTime;
        if (!BloodlineMayAct(raid.Comp, now) || target == npc.Comp.FailedTarget && now < npc.Comp.RetryTargetAfter
            || !IsBloodlineTarget(target) || !IsOnAssaultStation(raid.Comp, target))
        {
            npc.Comp.NextDecision = now;
            return;
        }

        if (!_interaction.InRangeUnobstructed(npc.Owner, target, 1.65f) || !_blocker.CanAttack(npc))
            return;

        if (!TryGetStructureWeapon(npc, out var weapon, out var melee)
            || !CanContinueBloodlineAction(npc.Comp, target, now))
        {
            DelayBloodlineTask(npc.Comp, target, now);
            return;
        }

        TrackBloodlineTarget(raid, target);
        _melee.AttemptLightAttack(npc, weapon, melee, target);
    }

    private bool CanContinueBloodlineAction(AutonomousRaiderComponent npc, EntityUid target, TimeSpan now)
    {
        var damage = Damage(target);
        if (npc.AssaultAttackTarget != target || now - npc.LastBloodlineAttempt > TimeSpan.FromSeconds(6)
            || damage != npc.LastBloodlineTargetDamage)
        {
            npc.AssaultAttackTarget = target;
            npc.AssaultActionProgressAt = now;
            npc.LastBloodlineTargetDamage = damage;
        }

        npc.LastBloodlineAttempt = now;
        return now - npc.AssaultActionProgressAt < TimeSpan.FromSeconds(5);
    }

    private bool TryRunBloodlineRangedAction(Entity<AutonomousRaiderComponent> npc, Entity<AutonomousRaidComponent> raid,
        EntityUid target, TimeSpan now)
    {
        if (!BloodlineMayAct(raid.Comp, now) || target == npc.Comp.FailedTarget && now < npc.Comp.RetryTargetAfter
            || !IsBloodlineTarget(target) || !IsOnAssaultStation(raid.Comp, target)
            || !IsOnAssaultStation(raid.Comp, npc.Owner) || !_blocker.CanAttack(npc)
            || !CanSee(npc, target, SightRange))
            return false;

        var position = Transform(target).Coordinates;
        if (!Transform(npc).Coordinates.TryDistance(EntityManager, position, out var distance)
            || !_interaction.InRangeUnobstructed(npc.Owner, target, SightRange,
                CollisionGroup.Impassable | CollisionGroup.InteractImpassable))
            return false;

        var origin = _transform.GetWorldPosition(npc);
        var shot = _transform.GetWorldPosition(target) - origin;
        if (shot.LengthSquared() < .001f || !SafeLineOfFire(npc, target, shot, origin))
            return false;

        if (now < npc.Comp.NextAction)
            return npc.Comp.BloodlineRangedTarget == target && now < npc.Comp.BloodlineRangedHoldUntil;
        if (!CanStartAction(npc))
            return false;

        if (TryUseGrenade(npc, raid.Comp, target, distance, now))
        {
            StopMoving(npc);
            TrackBloodlineTarget(raid, target);
            HoldBloodlinePosition(npc.Comp, target, npc.Comp.NextAction);
            return true;
        }

        if (FindGun(npc) is not { } weapon || !TryComp(weapon, out GunComponent? firearm))
            return false;

        if (_guns.GetAmmoCount(weapon) == 0)
        {
            if (!HasCompatibleMagazine(npc, weapon))
                return false;

            StopMoving(npc);
            _combatMode.SetInCombatMode(npc, false);
            if (!TryReload(npc, weapon))
                return false;

            HoldBloodlinePosition(npc.Comp, target, now + TimeSpan.FromSeconds(1));
            return true;
        }

        if (!TryPrepareCombatHand(npc, weapon))
            return false;

        if (TryComp(weapon, out WieldableComponent? grip) && !grip.Wielded)
        {
            if (HasComp<GunRequiresWieldComponent>(weapon) && !TryFreeCombatHand(npc, weapon))
                return false;
            if (!_wield.TryWield(weapon, grip, npc) && HasComp<GunRequiresWieldComponent>(weapon))
                return false;
        }

        if (!SafeLineOfFire(npc, target, shot, origin, firearm))
            return false;

        StopMoving(npc);
        if (!CanContinueBloodlineAction(npc.Comp, target, now))
        {
            DelayBloodlineTask(npc.Comp, target, now);
            return true;
        }

        if (TryComp(weapon, out ChamberMagazineAmmoProviderComponent? chamber) && chamber.BoltClosed is { } closed
            && (!closed || _slots.GetItemOrNull(weapon, SharedGunSystem.ChamberSlot) == null))
        {
            if (closed)
                _guns.SetBoltClosed(weapon, chamber, false, npc);
            _guns.SetBoltClosed(weapon, chamber, true, npc);
            HoldBloodlinePosition(npc.Comp, target, now + TimeSpan.FromSeconds(.42));
            return true;
        }

        _combatMode.SetInCombatMode(npc, true);
        TrackBloodlineTarget(raid, target);
        if (!_guns.AttemptShoot(npc, (weapon, firearm), position, target))
            return false;

        npc.Comp.ShotsAccepted++;
        HoldBloodlinePosition(npc.Comp, target, now + TimeSpan.FromSeconds(.5 - .27 * npc.Comp.CombatSkill));
        return true;
    }

    private static void HoldBloodlinePosition(AutonomousRaiderComponent npc, EntityUid target, TimeSpan until)
    {
        npc.BloodlineRangedTarget = target;
        npc.BloodlineRangedHoldUntil = until;
        npc.NextAction = until;
    }

    private void TrackBloodlineTarget(Entity<AutonomousRaidComponent> raid, EntityUid target)
    {
        var marker = EnsureComp<BloodlineTargetComponent>(target);
        marker.Raids.TryAdd(raid.Owner, false);
        raid.Comp.BloodlineTrackedTargets.Add(target);
        raid.Comp.BloodlineTrackingOwner = raid.Owner;
    }

    private static void DelayBloodlineTask(AutonomousRaiderComponent npc, EntityUid target, TimeSpan now)
    {
        npc.FailedTarget = target;
        npc.RetryTargetAfter = now + TimeSpan.FromSeconds(18);
        npc.AssaultAttackTarget = null;
        npc.BloodlineRangedTarget = null;
        npc.NextDecision = now;
    }

    private void OnBloodlineDamage(EntityUid target, BloodlineTargetComponent marker, DamageChangedEvent args)
    {
        if (!args.DamageIncreased || args.DamageDelta == null || args.Origin is not { } origin
            || !IsOperative(origin) || !TryComp(origin, out AutonomousRaiderComponent? source)
            || !marker.Raids.TryGetValue(source.Raid, out var credited) || credited
            || !TryComp(source.Raid, out AutonomousRaidComponent? raid)
            || !BloodlineMayAct(raid, _time.CurTime))
            return;

        var delta = args.DamageDelta.GetTotal().Float();
        var total = Damage(target);
        if (delta <= 0f || total <= 0f || total - delta > .001f)
            return;

        marker.Raids[source.Raid] = true;
        raid.BloodlinePoints += Math.Min(total, delta);
        raid.BloodlineDamagedObjects++;
    }

    private void CheckBloodlineObjective(Entity<AutonomousRaidComponent> raid, TimeSpan now)
    {
        if (raid.Comp.BloodlineEndsAt is { } endsAt && now >= endsAt)
            BeginExtraction(raid.Comp, now);
    }

    private void CloseBloodlineWindow(AutonomousRaidComponent raid)
    {
        if (raid.Mission.Kind != RaidMission.Bloodline)
            return;

        if (!raid.BloodlineWindowClosed)
        {
            raid.BloodlineWindowClosed = true;
            raid.BloodlineWindowComplete = raid.BloodlineEndsAt is { } end && _time.CurTime >= end;
        }

        ClearBloodlineTracking(raid);
    }

    private void OnBloodlineTargetShutdown(EntityUid target, BloodlineTargetComponent marker, ComponentShutdown args)
    {
        foreach (var owner in marker.Raids.Keys)
        {
            if (TryComp(owner, out AutonomousRaidComponent? raid))
                raid.BloodlineTrackedTargets.Remove(target);
        }
    }

    private void ClearBloodlineTracking(AutonomousRaidComponent raid)
    {
        if (raid.BloodlineTrackingOwner is { } owner)
        {
            foreach (var target in raid.BloodlineTrackedTargets)
            {
                if (!TryComp(target, out BloodlineTargetComponent? marker))
                    continue;

                marker.Raids.Remove(owner);
                if (marker.Raids.Count == 0)
                    RemComp<BloodlineTargetComponent>(target);
            }
        }

        raid.BloodlineTrackedTargets.Clear();
        raid.BloodlineTrackingOwner = null;
    }
}
