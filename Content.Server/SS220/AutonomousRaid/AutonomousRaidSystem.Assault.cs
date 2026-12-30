// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Server.Destructible;
using Content.Shared.Mobs.Components;
using Content.Shared.NPC.Components;
using Content.Shared.SS220.AutonomousRaid;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private const float AssaultDamageGoal = 20f;
    private static readonly TimeSpan AssaultCheckInterval = TimeSpan.FromSeconds(3);

    private bool IsAssaultTarget(EntityUid target)
    {
        return IsBreakableRaidStructure(target) && GetRaidStructureKind(target) is RaidStructureKind.Equipment or RaidStructureKind.Power;
    }

    private bool IsOnAssaultStation(AutonomousRaidComponent raid, EntityUid target)
    {
        return TryComp(target, out TransformComponent? xform)
            && xform.GridUid is { } grid && grid != raid.Shuttle && _station.GetOwningStation(target) == raid.Station;
    }

    private bool IsAssaultOpponent(AutonomousRaidComponent raid, EntityUid target)
    {
        if (TerminatingOrDeleted(target) || HasComp<AutonomousRaiderComponent>(target)
            || !_mobState.IsAlive(target) || !IsOnAssaultStation(raid, target))
            return false;

        if (!HasComp<NpcFactionMemberComponent>(target))
            return true;

        if (raid.Leader is { } leader && HasComp<NpcFactionMemberComponent>(leader))
            return !_factions.IsEntityFriendly(leader, target);

        foreach (var member in raid.Members)
        {
            if (HasComp<NpcFactionMemberComponent>(member))
                return !_factions.IsEntityFriendly(member, target);
        }

        return !_factions.IsFactionFriendly(RaidFaction, target);
    }

    private bool HasAssaultDamage(AutonomousRaidComponent raid, EntityUid target)
    {
        if (!raid.AssaultDamageBaseline.TryGetValue(target, out var baseline))
            return false;

        return TerminatingOrDeleted(target)
            || TryComp(target, out DestructibleComponent? destructible) && destructible.IsBroken
            || Damage(target) - baseline >= AssaultDamageGoal;
    }

    private RaidOrder FindAssaultOrder(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, TimeSpan now)
    {
        var order = default(RaidOrder);
        if (!IsOnAssaultStation(raid, npc.Owner) || npc.Comp.Hostile != null)
            return order;

        var state = npc.Comp;
        if (state.Intent == RaidIntent.Move && state.Target is { } contact
            && state.Observations.TryGetValue(contact, out var lastSeen)
            && HasComp<MobStateComponent>(contact)
            && xform.Coordinates.TryDistance(EntityManager, lastSeen.Position, out var remaining) && remaining <= 1.6f)
        {
            state.AssaultCheckedContact = contact;
            state.AssaultCheckedAt = lastSeen.SeenAt;
        }

        var equipmentQuotaReached = raid.SabotagedCount >= Math.Max(1, raid.Mission.SabotageCount);
        foreach (var (target, observed) in state.Observations)
        {
            var age = now - observed.SeenAt;
            if (age > TimeSpan.FromSeconds(15) || target == state.FailedTarget && now < state.RetryTargetAfter
                || observed.Position.EntityId != xform.GridUid || IsRaidWaypointBlocked(state, observed.Position)
                || !xform.Coordinates.TryDistance(EntityManager, observed.Position, out var distance) || distance > 18f)
                continue;

            if (HasComp<MobStateComponent>(target))
            {
                if (age > TimeSpan.FromSeconds(10) || distance <= 1.6f || !IsAssaultOpponent(raid, target) || IsProtectedHostage(target)
                    || state.AssaultCheckedContact == target && state.AssaultCheckedAt >= observed.SeenAt)
                    continue;

                var searchScore = 62f - distance * .35f - (float) age.TotalSeconds
                    + (state.Role == RaidRole.Scout ? 4f : 0f);
                ConsiderSquadTask(npc, raid, now, ref order, new RaidOrder(RaidIntent.Move, searchScore, observed.Position, target));
                continue;
            }

            if (equipmentQuotaReached || !IsAssaultTarget(target) || !IsOnAssaultStation(raid, target)
                || HasAssaultDamage(raid, target))
                continue;

            var score = ScoreRaidStructure(GetRaidStructureKind(target), distance) - (npc.Comp.Role switch
            {
                RaidRole.Engineer => 6f,
                RaidRole.Assault => 10f,
                RaidRole.Pilot or RaidRole.Medic => 22f,
                _ => 15f,
            });
            if (state.Intent == RaidIntent.Use && state.Target == target && state.AssaultAttackTarget == target
                && now - state.AssaultActionProgressAt < TimeSpan.FromSeconds(5))
                score += 6f;

            ConsiderSquadTask(npc, raid, now, ref order, new RaidOrder(RaidIntent.Use, score, observed.Position, target));
        }

        return order;
    }

    private void RunAssaultAction(Entity<AutonomousRaiderComponent> npc, Entity<AutonomousRaidComponent> raid,
        EntityUid target, EntityUid? tool)
    {
        var now = _time.CurTime;
        if (raid.Comp.Phase != RaidPhase.Active)
            return;

        if (!IsAssaultTarget(target) || !IsOnAssaultStation(raid.Comp, target) || HasAssaultDamage(raid.Comp, target))
        {
            npc.Comp.NextDecision = now;
            return;
        }

        if (!_interaction.InRangeUnobstructed(npc.Owner, target, 1.65f) || !_blocker.CanAttack(npc))
            return;

        if (npc.Comp.AssaultAttackTarget != target)
        {
            npc.Comp.AssaultAttackTarget = target;
            npc.Comp.AssaultActionProgressAt = now;
            npc.Comp.AssaultIneffectiveHits = 0;
        }

        if (!TryGetStructureWeapon(npc, out var weapon, out var melee))
        {
            DelayAssaultTask(npc.Comp, target, now, true);
            return;
        }

        var before = Damage(target);
        if (!_melee.AttemptLightAttack(npc, weapon, melee, target))
        {
            DelayAssaultTask(npc.Comp, target, now, false);
            return;
        }
        var removed = TerminatingOrDeleted(target);
        var broken = TryComp(target, out DestructibleComponent? destructible) && destructible.IsBroken;
        if (removed || broken || Damage(target) > before)
        {
            raid.Comp.AssaultDamageBaseline.TryAdd(target, before);
            npc.Comp.AssaultActionProgressAt = now;
            npc.Comp.AssaultIneffectiveHits = 0;
            if (HasAssaultDamage(raid.Comp, target))
            {
                QueueCue(npc.Comp, RaidCue.FoundObjective, target);
                npc.Comp.NextDecision = _time.CurTime;
            }
        }
        else
            DelayAssaultTask(npc.Comp, target, now, true);
    }

    private static void DelayAssaultTask(AutonomousRaiderComponent state, EntityUid target, TimeSpan now, bool ineffective)
    {
        if (ineffective)
            state.AssaultIneffectiveHits++;

        if (state.AssaultIneffectiveHits < 3 && now - state.AssaultActionProgressAt < TimeSpan.FromSeconds(6))
            return;

        state.AssaultIneffectiveHits = 0;
        state.FailedTarget = target;
        state.RetryTargetAfter = now + TimeSpan.FromSeconds(18);
        state.NextDecision = now;
    }

    private void CheckAssaultObjective(Entity<AutonomousRaidComponent> raid, TimeSpan now)
    {
        var state = raid.Comp;
        if (now < state.NextAssaultCheck)
            return;

        state.NextAssaultCheck = now + AssaultCheckInterval;
        var activeOpponents = 0;
        var mobs = EntityQueryEnumerator<MobStateComponent>();
        while (mobs.MoveNext(out var uid, out _))
        {
            if (IsAssaultOpponent(state, uid))
                activeOpponents++;
        }

        state.AssaultRemainingOpponents = activeOpponents;
        state.AssaultPeakOpponents = Math.Max(state.AssaultPeakOpponents, activeOpponents);
        var damaged = 0;
        foreach (var (target, _) in state.AssaultDamageBaseline)
        {
            if (HasAssaultDamage(state, target))
                damaged++;
        }

        state.SabotagedCount = damaged;
        if (activeOpponents != 0 || damaged < Math.Max(1, state.Mission.SabotageCount))
            return;

        state.ObjectiveAchieved = true;
        BeginExtraction(state, now);
    }
}
