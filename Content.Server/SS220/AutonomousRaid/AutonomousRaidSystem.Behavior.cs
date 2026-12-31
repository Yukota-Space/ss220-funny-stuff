// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Server.GameTicking;
using Content.Server.NPC.Components;
using Content.Server.NPC.HTN;
using Content.Server.NPC.Systems;
using Content.Shared.CombatMode;
using Content.Shared.Damage.Systems;
using Robust.Shared.Random;
using Content.Shared.DoAfter;
using Content.Shared.Doors.Components;
using Content.Shared.Item;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Movement.Pulling.Systems;
using Content.Shared.Physics;
using Content.Shared.Shuttles.Components;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.Storage.Components;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Utility;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private NPCSteeringSystem _steering = default!;
    [Dependency] private SharedCombatModeSystem _combatMode = default!;
    [Dependency] private PullingSystem _pulling = default!;
    [Dependency] private SharedContainerSystem _containers = default!;

    private const float SightRange = 8.5f;
    private const float CloseContactRange = 3f;
    private const int MemoryCapacity = 64;
    private static readonly TimeSpan MemoryDuration = TimeSpan.FromSeconds(55);

    private readonly record struct RaidOrder(RaidIntent Intent, float Score, EntityCoordinates? Position = null,
        EntityUid? Target = null, EntityUid? Tool = null);

    private void InitializeBehavior()
    {
        SubscribeLocalEvent<AutonomousRaiderComponent, RaidDoorObstacleEvent>(OnRaidDoorObstacle);
        SubscribeLocalEvent<GunComponent, GunShotEvent>(OnRaidGunshot);
        SubscribeLocalEvent<AutonomousRaiderComponent, DamageChangedEvent>(OnDamaged);
        SubscribeLocalEvent<AutonomousRaiderComponent, MobStateChangedEvent>(OnStateChanged);
        SubscribeLocalEvent<AutonomousRaiderComponent, ComponentShutdown>(OnRaiderShutdown);
    }

    private void OnDamaged(EntityUid uid, AutonomousRaiderComponent component, DamageChangedEvent args)
    {
        Entity<AutonomousRaiderComponent> npc = (uid, component);
        if (!args.DamageIncreased || !_mobState.IsAlive(npc))
            return;

        npc.Comp.NextDecision = _time.CurTime;
        npc.Comp.Stress = Math.Min(1f, npc.Comp.Stress + .07f * (1.3f - npc.Comp.Composure));
        npc.Comp.ThreatUntil = _time.CurTime + TimeSpan.FromSeconds(12);
        if (args.Origin is { } attacker && attacker != npc.Owner
            && (!TryComp(attacker, out AutonomousRaiderComponent? ally) || ally.Raid != npc.Comp.Raid))
            npc.Comp.LastAggressor = attacker;

        var damage = Damage(uid);
        if (damage >= 85f)
            QueueCue(npc.Comp, RaidCue.Critical);
        else if (damage >= 18f)
            QueueCue(npc.Comp, RaidCue.Wounded);
    }

    private void OnStateChanged(EntityUid uid, AutonomousRaiderComponent component, MobStateChangedEvent args)
    {
        Entity<AutonomousRaiderComponent> npc = (uid, component);
        switch (args.NewMobState)
        {
            case MobState.Critical:
                npc.Comp.CasualtyShelter = null;
                StopMoving(npc);
                CancelPull(npc);
                npc.Comp.NeedsTreatment = true;
                break;
            case MobState.Alive:
                npc.Comp.NextDecision = _time.CurTime;
                break;
            case MobState.Dead:
                StopMoving(npc);
                CancelPull(npc);
                if (TryComp(npc.Comp.Raid, out AutonomousRaidComponent? raid))
                    ReportPotentialLoss(npc, raid);
                break;
        }
    }

    private void OnRaiderShutdown(EntityUid uid, AutonomousRaiderComponent component, ComponentShutdown args)
    {
        Entity<AutonomousRaiderComponent> npc = (uid, component);
        EndCasualtyRescue(npc);
        StopMoving(npc);
        if (TryComp(npc.Comp.Raid, out AutonomousRaidComponent? raid))
        {
            if (_ticker.RunLevel == GameRunLevel.InRound && !_mobState.IsDead(npc))
                ReportPotentialLoss(npc, raid);
            raid.Members.Remove(npc);
        }
    }

    private void ReportPotentialLoss(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid)
    {
        raid.Casualties++;
        foreach (var member in raid.Members)
        {
            if (member == npc.Owner || !TryComp(member, out AutonomousRaiderComponent? other) || !_mobState.IsAlive(member)
                || !CanSee(member, npc, SightRange) || !other.ReportedCasualties.Add(npc))
                continue;

            raid.LastLoss = npc;
            other.LostCount++;
            other.Stress = Math.Min(1f, other.Stress + .2f * (1.4f - other.Composure) + .09f * Trust(other, npc));
            QueueCue(other, RaidCue.Loss, npc);
        }
    }

    private void Think(Entity<AutonomousRaiderComponent> npc, HTNComponent brain, TransformComponent xform,
        AutonomousRaidComponent raid, TimeSpan now)
    {
        if (HasComp<ActorComponent>(npc))
            return;

        var order = new RaidOrder(RaidIntent.Hold, 0f);
        if (npc.Comp.Surrendered)
        {
            SetOrder(npc, brain, new RaidOrder(RaidIntent.Surrender, 1));
            return;
        }

        if (TryGetFlightOrder(npc, xform, raid, now, out var flightOrder))
        {
            SetOrder(npc, brain, flightOrder);
            return;
        }

        if (WaitForRaidRecovery(npc, now))
            return;

        FinishCorpseLoot(npc, now);

        if (now >= npc.Comp.NextEquipmentCheck)
        {
            npc.Comp.NextEquipmentCheck = now + TimeSpan.FromSeconds(2.4 + _random.NextFloat(0, .6f));
            ReadInventory(npc);
            CheckAtmosphere(npc, xform);
            UpdateRaidLighting(npc, raid, now);
            ReadyRaidWeapon(npc, raid);
        }

        Observe(npc, xform, raid, now);
        SurveyRaidDoors(npc, now);
        if (UpdateRaidNavigationWatchdog(npc, brain, xform, raid, now))
            return;
        if (raid.Phase is RaidPhase.Briefing or RaidPhase.Inbound)
        {
            if (xform.GridUid != raid.Shuttle && Transform(raid.Shuttle).MapUid == xform.MapUid)
                SetOrder(npc, brain, new RaidOrder(RaidIntent.Move, 130, npc.Comp.StagingPosition));
            else if (CommandsHelm(npc, raid, now))
                SetOrder(npc, brain, new RaidOrder(RaidIntent.Pilot, 88, Transform(raid.Console).Coordinates, raid.Console));
            else
                SetOrder(npc, brain, order);
            return;
        }
        var onShuttle = xform.GridUid == raid.Shuttle;
        var onStation = xform.GridUid != null && _station.GetOwningStation(npc) == raid.Station;
        if (onStation && raid.Phase == RaidPhase.Active)
            RememberSearchSector(raid, xform, now);

        if (!npc.Comp.HasBoarded && onStation)
        {
            npc.Comp.HasBoarded = true;
            QueueCue(npc.Comp, RaidCue.Moving);
        }
        else if (npc.Comp.HasBoarded && onShuttle && raid.Phase == RaidPhase.Extracting && npc.Comp.PreviousWaypoint != raid.Rendezvous)
        {
            npc.Comp.PreviousWaypoint = raid.Rendezvous;
            QueueCue(npc.Comp, RaidCue.Boarding);
        }

        var ceasefire = raid.Mission.Kind == RaidMission.Bloodline && !BloodlineMayAct(raid, now);
        var hostile = ceasefire ? null : npc.Comp.Hostile;
        var damage = Damage(npc);
        var danger = hostile != null || now < npc.Comp.ThreatUntil;
        npc.Comp.Stress = Math.Clamp(npc.Comp.Stress + (danger ? .023f * (1.3f - npc.Comp.Composure) : -.027f), 0, 1);
        if (danger && npc.Comp.Stress > .65f && npc.Comp.Courage < .55f)
            QueueCue(npc.Comp, RaidCue.Fear);

        if (CommandsHelm(npc, raid, now))
            Consider(ref order, new RaidOrder(RaidIntent.Pilot, 88, Transform(raid.Console).Coordinates, raid.Console));

        if (hostile is { } threat && npc.Comp.LastHostilePosition is { } contact)
        {
            var fightScore = 58 + 28 * npc.Comp.Aggression + 14 * npc.Comp.CombatSkill - damage * .34f;
            if (npc.Comp.Role == RaidRole.Assault)
                fightScore += 12;

            if (npc.Comp.VisibleHostiles.Count == 0)
                fightScore -= 11;
            else if (raid.Phase == RaidPhase.Active && !npc.Comp.NeedsAir && damage < 45f
                && npc.Comp.VisibleHostiles.Contains(threat)
                && xform.Coordinates.TryDistance(EntityManager, contact, out var combatDistance))
            {
                if (combatDistance <= CloseContactRange)
                    fightScore = MathF.Max(fightScore, NuclearFightPriority);
                else if (raid.Mission.Kind == RaidMission.Nuclear && npc.Comp.LastAggressor == threat && combatDistance < 5f)
                    fightScore = MathF.Max(fightScore, NuclearFightPriority - .5f);
            }

            Consider(ref order, new RaidOrder(RaidIntent.Fight, fightScore, npc.Comp.ContactSearchPoint ?? contact, threat));
        }

        if (!ceasefire)
            ScoreHostageOrder(npc, raid, xform, now, ref order);
        ScoreSurvival(npc, raid, xform, damage, hostile, now, ref order);
        ScoreDroppedIssuedWeapon(npc, raid, ref order);
        var reservesHelm = raid.Mission.Kind != RaidMission.Bloodline && onShuttle && npc.Comp.Role == RaidRole.Pilot && raid.Pilot == npc.Owner
            && raid.Members.Count >= 4 && raid.MissionActor is { } runner && runner != npc.Owner;
        if (raid.Phase == RaidPhase.Active && !onStation && !reservesHelm)
        {
            if (raid.StationRendezvous == null && now >= raid.NextRouteCheck)
            {
                raid.NextRouteCheck = now + TimeSpan.FromSeconds(9);
                RefreshBoardingRoute(raid);
            }

            if (GetCrossingDestination(raid, npc.Owner, true) is { } destination)
                Consider(ref order, new RaidOrder(RaidIntent.Move, npc.Comp.NeedsAir ? 47 : 68, destination));
        }

        if (raid.Phase == RaidPhase.Extracting && !WaitingForBloodlineRescue(raid))
        {
            if (!onShuttle && raid.StationAirlock == null && now >= raid.NextRouteCheck)
            {
                raid.NextRouteCheck = now + TimeSpan.FromSeconds(9);
                RefreshBoardingRoute(raid);
            }

            if (!onShuttle && GetCrossingDestination(raid, npc.Owner, false) is { } rendezvous)
                Consider(ref order, new RaidOrder(RaidIntent.Move, 83, rendezvous));
            else if (onShuttle && npc.Comp.HasBoarded)
                Consider(ref order, new RaidOrder(RaidIntent.Move, 26, npc.Comp.StagingPosition));
        }

        if (raid.Phase == RaidPhase.Active)
        {
            if (onStation || raid.Mission.Kind == RaidMission.Nuclear
                && (raid.Payload != null || raid.NuclearDisk != null && raid.MissionActor == npc.Owner))
                Consider(ref order, FindMissionOrder(npc, raid, xform, now));
            if (onStation && now >= npc.Comp.PauseForConversationUntil)
            {
                ScoreHeardGunshot(npc, xform, now, ref order);
                ScoreExploration(npc, raid, xform, now, ref order);
            }
        }

        if (raid.Phase == RaidPhase.Active)
            ScoreCorpseLoot(npc, raid, xform, now, ref order);
        if (raid.Phase is RaidPhase.Active or RaidPhase.Extracting || onShuttle)
            ScoreEquipment(npc, raid, now, ref order);
        ScoreRepairs(npc, raid, ref order);
        if (!ceasefire && raid.Phase == RaidPhase.Active)
            ScoreRaidAccess(npc, raid, xform, now, ref order);

        if (raid.Phase == RaidPhase.Active && npc.Comp.Intent == RaidIntent.Use
            && npc.Comp.Target is { } currentTask && !TerminatingOrDeleted(currentTask)
            && npc.Comp.Hostile == null && !npc.Comp.NeedsAir && order.Score < 70
            && order.Intent is RaidIntent.Hold or RaidIntent.Move or RaidIntent.Loot
            && TryComp(npc, out DoAfterComponent? doing) && doing.DoAfters.Count > 0)
            return;

        var finishedSupport = npc.Comp.Intent is RaidIntent.Treat or RaidIntent.Rescue
            && order.Intent is RaidIntent.Move or RaidIntent.Hold or RaidIntent.Fight;
        SetOrder(npc, brain, order);
        if (finishedSupport && npc.Comp.Intent == order.Intent)
            ReadyRaidWeapon(npc, raid);
    }

    private static void Consider(ref RaidOrder order, RaidOrder candidate)
    {
        if (candidate.Score > order.Score)
            order = candidate;
    }

    private void SetOrder(Entity<AutonomousRaiderComponent> npc, HTNComponent brain, RaidOrder order)
    {
        if (npc.Comp.CasualtyPatient is { } priorPatient && (order.Intent != RaidIntent.Rescue || priorPatient != order.Target))
            EndCasualtyRescue(npc);

        if (order.Intent == RaidIntent.Rescue && npc.Comp.CasualtyPatient == null &&
            (order.Target is not { } patient || !TryClaimCasualty(npc, patient)))
            order = new RaidOrder(RaidIntent.Hold, 0f);

        if (npc.Comp.Intent != order.Intent || npc.Comp.Target != order.Target || npc.Comp.Tool != order.Tool)
        {
            ResetRoute(npc.Comp);
            npc.Comp.NextAction = _time.CurTime;
        }

        if (npc.Comp.Intent != order.Intent)
        {
            if (npc.Comp.Intent == RaidIntent.Fight)
                CancelCombatReload(npc.Comp);

            npc.Comp.Intent = order.Intent;
            brain.Blackboard.SetValue(RaidTaskOperator.IntentKey, order.Intent);
            _htn.Replan(brain);
        }

        npc.Comp.Target = order.Target;
        npc.Comp.Tool = order.Tool;
        npc.Comp.Destination = order.Position;
    }

    internal HTNOperatorStatus RunTask(EntityUid uid, RaidIntent intent, float frameTime)
    {
        if (!TryComp(uid, out AutonomousRaiderComponent? npc) || npc.Intent != intent || HasComp<ActorComponent>(uid)
            || !TryComp(npc.Raid, out AutonomousRaidComponent? raid) || raid.Halted || !_mobState.IsAlive(uid))
            return HTNOperatorStatus.Failed;

        if (raid.Mission.Kind == RaidMission.Bloodline && !BloodlineMayAct(raid, _time.CurTime)
            && intent is RaidIntent.Fight or RaidIntent.Use or RaidIntent.Captive)
        {
            StopMoving(uid);
            return HTNOperatorStatus.Failed;
        }

        if (WaitForRaidRecovery((uid, npc), _time.CurTime))
            return HTNOperatorStatus.Continuing;

        if (!npc.Surrendered && intent != RaidIntent.Surrender && RecoverOffGrid((uid, npc), raid, Transform(uid)))
            return HTNOperatorStatus.Continuing;

        if (RunWatchdogDetour((uid, npc), raid, _time.CurTime))
            return HTNOperatorStatus.Continuing;

        if (intent != RaidIntent.Fight && _combatMode.IsInCombatMode(uid))
            _combatMode.SetInCombatMode(uid, false);

        var ent = (uid, npc);
        var now = _time.CurTime;
        switch (intent)
        {
            case RaidIntent.Hold:
                StopMoving(uid);
                break;
            case RaidIntent.Surrender:
                StopMoving(uid);
                RunSurrender(ent);
                break;
            case RaidIntent.Move:
                if (TryRunFlightSeatMove(ent, raid))
                    break;

                if (npc.Destination is { } move)
                    TryMoveTo(ent, raid, move, .65f);
                break;
            case RaidIntent.Fight:
                RunCombat(ent, raid, frameTime);
                break;
            case RaidIntent.Captive:
                RunHostageTask(ent, raid, now);
                break;
            case RaidIntent.Rescue:
                RunRescue(ent, raid);
                break;
            case RaidIntent.Pilot:
            case RaidIntent.Treat:
            case RaidIntent.Use:
            case RaidIntent.Loot:
            case RaidIntent.Repair:
                if (npc.Target is not { } target || TerminatingOrDeleted(target) || npc.Destination is not { } destination)
                    return HTNOperatorStatus.Failed;

                if (intent == RaidIntent.Use && raid.Mission.Kind == RaidMission.Bloodline && npc.AccessConsole != target
                    && IsBloodlineTarget(target) && TryRunBloodlineRangedAction(ent, (npc.Raid, raid), target, now))
                    break;

                var interactionRange = intent == RaidIntent.Use && raid.Mission.Kind is (RaidMission.Assault or RaidMission.Bloodline)
                    ? 1.65f : Content.Shared.Interaction.SharedInteractionSystem.InteractionRange;
                if (target != uid && !_interaction.InRangeUnobstructed(uid, target, interactionRange))
                {
                    TryMoveTo(ent, raid, destination, 1.15f, target, interactionRange);
                    break;
                }

                StopMoving(uid);
                if (now < npc.NextAction || !CanStartAction(uid))
                    break;

                npc.NextAction = now + TimeSpan.FromSeconds(.65 + (1f - npc.TechnicalSkill) * .35);
                switch (intent)
                {
                    case RaidIntent.Pilot:
                        RunPilot(ent, (npc.Raid, raid));
                        break;
                    case RaidIntent.Treat:
                        RunTreatment(ent, target, npc.Tool);
                        break;
                    case RaidIntent.Use:
                        if (!TryRunRaidAccessAction(ent, (npc.Raid, raid), target, npc.Tool))
                            RunMissionAction(ent, (npc.Raid, raid), target, npc.Tool);
                        break;
                    case RaidIntent.Loot:
                        RunLoot(ent, target, npc.Tool);
                        break;
                    case RaidIntent.Repair:
                        RunRepair(ent, target, npc.Tool);
                        break;
                }
                break;
        }

        return HTNOperatorStatus.Continuing;
    }

    private bool CanStartAction(EntityUid uid)
    {
        return _blocker.CanInteract(uid, null)
            && (!TryComp(uid, out DoAfterComponent? doing) || doing.DoAfters.Count == 0);
    }

    private void Observe(Entity<AutonomousRaiderComponent> npc, TransformComponent xform, AutonomousRaidComponent raid, TimeSpan now)
    {
        ExpireRaidObservations(npc.Comp, raid, now);
        npc.Comp.Nearby.Clear();
        npc.Comp.VisibleHostiles.Clear();
        var range = SightRange + (npc.Comp.Role == RaidRole.Scout ? 1f : 0f);
        _lookup.GetEntitiesInRange(xform.Coordinates, range, npc.Comp.Nearby, LookupFlags.Static | LookupFlags.Dynamic);
        EntityUid? hostile = null;
        foreach (var entity in npc.Comp.Nearby)
        {
            if (entity == npc.Owner || TerminatingOrDeleted(entity))
                continue;

            var isMob = HasComp<MobStateComponent>(entity);
            var objective = !isMob && IsObjectiveEntity(raid, entity);
            if (!isMob && !objective && (!CanLoot(entity)
                || npc.Comp.KnownItems.Count >= LootMemoryCapacity && !npc.Comp.KnownItems.Contains(entity)))
                continue;

            if (_containers.IsEntityInContainer(entity) || !CanSee(npc, entity, range))
                continue;

            if (isMob)
            {
                Remember(npc.Comp, entity, ContactPosition(Transform(entity)), now);
                if (IsRelevantThreat(npc, raid, entity))
                    npc.Comp.VisibleHostiles.Add(entity);
            }
            else
            {
                Remember(npc.Comp, entity, Transform(entity).Coordinates, now);
                npc.Comp.KnownItems.Add(entity);
            }
        }

        if (npc.Comp.VisibleHostiles.Count > 0)
            hostile = PickObservedThreat(npc, raid, xform, range, now);

        if (hostile is { } newTarget)
        {
            if (npc.Comp.Hostile == null)
            {
                npc.Comp.CombatReactionUntil = now + TimeSpan.FromSeconds(1.05 - npc.Comp.CombatSkill * .75
                    + _random.NextFloat(0f, .22f));
                QueueCue(npc.Comp, RaidCue.Contact, newTarget);
            }

            RememberVisibleContact(npc.Comp, newTarget, ContactPosition(Transform(newTarget)), now);
            npc.Comp.ThreatUntil = now + ContactMemory;
        }
        else if (npc.Comp.Hostile is { } previous && now - npc.Comp.LastHostileAt < ContactMemory
            && !TerminatingOrDeleted(previous) && IsRelevantThreat(npc, raid, previous)
            && (npc.Comp.FailedTarget != previous || now >= npc.Comp.RetryTargetAfter)
            && npc.Comp.LastHostilePosition is { } lastContact
            && xform.Coordinates.TryDistance(EntityManager, lastContact, out _))
        {
            if (now - npc.Comp.LastHostileAt < TimeSpan.FromSeconds(1.6))
                QueueCue(npc.Comp, RaidCue.LostContact);
        }
        else
            ForgetHostileContact(npc.Comp);
        RememberVisited(npc.Comp, xform, now);
    }

    private bool IsRelevantThreat(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, EntityUid target)
    {
        if (IsNuclearDiskDefender(raid, target))
            return true;

        if (!_mobState.IsAlive(target) || HasComp<AutonomousRaiderComponent>(target) || _factions.IsEntityFriendly(npc.Owner, target)
            || IsProtectedHostage(target))
            return false;

        if (target == npc.Comp.LastAggressor && _time.CurTime < npc.Comp.ThreatUntil)
            return true;

        if (raid.Mission.Kind is (RaidMission.Assault or RaidMission.Bloodline) && raid.Phase == RaidPhase.Active)
            return IsAssaultOpponent(raid, target);

        var assault = raid.Phase == RaidPhase.Active && npc.Comp.Aggression > .67f && npc.Comp.Role != RaidRole.Medic;
        var closePlayer = raid.Phase == RaidPhase.Active && HasComp<ActorComponent>(target)
            && CanSee(npc, target, CloseContactRange);
        return (closePlayer || assault || _combatMode.IsInCombatMode(target)) && _factions.IsFactionHostile(RaidFaction, target);
    }

    private bool CanSee(EntityUid viewer, EntityUid target, float range)
    {
        return !TerminatingOrDeleted(viewer) && !TerminatingOrDeleted(target)
            && _interaction.InRangeUnobstructed(viewer, target, range, CollisionGroup.Opaque);
    }

    private static float Trust(AutonomousRaiderComponent component, EntityUid other)
    {
        return component.Trust.GetValueOrDefault(other, .35f);
    }

    private static void Remember(AutonomousRaiderComponent npc, EntityUid uid, EntityCoordinates coords, TimeSpan now)
    {
        if (npc.Observations.Count >= MemoryCapacity && !npc.Observations.ContainsKey(uid))
        {
            var oldest = now;
            EntityUid? forgotten = null;
            foreach (var (entity, note) in npc.Observations)
            {
                if (note.SeenAt > oldest || entity == npc.Target || entity == npc.Hostile)
                    continue;

                forgotten = entity;
                oldest = note.SeenAt;
            }

            if (forgotten is not { } entry)
                return;

            npc.Observations.Remove(entry);
            npc.KnownItems.Remove(entry);
        }

        npc.Observations[uid] = (coords, now);
    }

    private void RememberVisited(AutonomousRaiderComponent npc, TransformComponent xform, TimeSpan now)
    {
        if (!TryComp(xform.GridUid, out MapGridComponent? grid))
            return;

        var gridUid = xform.GridUid.Value;
        var index = _map.TileIndicesFor(gridUid, grid, xform.Coordinates);
        var coords = _map.GridTileToLocal(gridUid, grid, index);
        if (npc.Visited.Count >= MemoryCapacity && !npc.Visited.ContainsKey(coords))
        {
            var oldest = now;
            EntityCoordinates? point = null;
            foreach (var (entry, time) in npc.Visited)
            {
                if (time > oldest)
                    continue;

                point = entry;
                oldest = time;
            }

            if (point is { } discard)
                npc.Visited.Remove(discard);
        }

        npc.Visited[coords] = now;
    }

    private void ScoreExploration(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TransformComponent xform,
        TimeSpan now, ref RaidOrder order)
    {
        if (order.Score >= 33)
            return;

        if (!TryComp(xform.GridUid, out MapGridComponent? grid))
            return;

        var gridUid = xform.GridUid.Value;
        var slot = SearchSlot(npc, raid);
        ReadSquadContacts(npc, raid, now);
        if (TryGetSquadRallyPoint(npc, raid, xform, gridUid, grid, slot, now, out var rally))
        {
            Consider(ref order, rally);
            return;
        }

        if (npc.Comp.ExploreTarget is { } point && point.EntityId == gridUid && now < npc.Comp.ExploreUntil
            && !IsRaidWaypointBlocked(npc.Comp, point)
            && xform.Coordinates.TryDistance(EntityManager, point, out var remaining) && remaining > .9f)
        {
            if (remaining + .8f < npc.Comp.ExploreBestDistance)
            {
                npc.Comp.ExploreBestDistance = remaining;
                npc.Comp.ExploreUntil = now + TimeSpan.FromSeconds(12);
            }

            Consider(ref order, new RaidOrder(RaidIntent.Move, 28, point));
            return;
        }

        var origin = _map.TileIndicesFor(gridUid, grid, xform.Coordinates);
        var center = _map.GridTileToLocal(gridUid, grid, origin);
        EntityCoordinates? best = null;
        var bestScore = float.NegativeInfinity;
        for (var i = 0; i < SearchDirections.Length * 4; i++)
        {
            if (i >= SearchDirections.Length * 2 && bestScore > 0
                || i >= SearchDirections.Length * 3 && best != null)
                break;

            var offset = SampleSearchOffset(i, slot);
            var length = offset.Length;
            if (length < 1 || length > 8 || !_map.TryGetTileRef(gridUid, grid, origin + offset, out var tile) || tile.Tile.IsEmpty)
                continue;

            var target = _map.GridTileToLocal(gridUid, grid, origin + offset);
            if (IsRaidWaypointBlocked(npc.Comp, target))
                continue;

            var score = length * .35f + ScoreSearchCoverage(raid, target, now)
                + ScoreSearchSpace(target, target.Position - center.Position, slot);
            if (npc.Comp.Visited.TryGetValue(target, out var seenAt) && now - seenAt < MemoryDuration)
                score -= 10;
            if (npc.Comp.PreviousWaypoint is { } previous && previous.TryDistance(EntityManager, target, out var oldDistance)
                && oldDistance < 2.5f)
                score -= 5;

            if (score <= bestScore || !IsOpenRaidFloor(tile)
                || !_interaction.InRangeUnobstructed(npc, target, SightRange, CollisionGroup.Opaque)
                || IsHazardousAir(target))
                continue;

            best = target;
            bestScore = score;
        }
        foreach (var nearby in npc.Comp.Nearby)
        {
            if (!TryComp(nearby, out DoorComponent? door) || door.State != DoorState.Closed
                || !CanSee(npc, nearby, 7f) || GetRaidDoorCost(npc, nearby, door, now) <= 0f)
                continue;

            var doorPoint = Transform(nearby).Coordinates;
            if (doorPoint.EntityId != gridUid || !xform.Coordinates.TryDistance(EntityManager, doorPoint, out var length))
                continue;

            var doorIndex = _map.TileIndicesFor(gridUid, grid, doorPoint);
            var delta = doorIndex - origin;
            if (delta == Vector2i.Zero)
                continue;
            for (var axis = 0; axis < 2; axis++)
            {
                var step = axis == 0 ? new Vector2i(Math.Sign(delta.X), 0) : new Vector2i(0, Math.Sign(delta.Y));
                if (step == Vector2i.Zero || !_map.TryGetTileRef(gridUid, grid, doorIndex + step, out var farTile)
                    || !IsOpenRaidFloor(farTile))
                    continue;

                var target = _map.GridTileToLocal(gridUid, grid, doorIndex + step);
                if (IsRaidWaypointBlocked(npc.Comp, target) || IsHazardousAir(target)
                    || npc.Comp.Visited.TryGetValue(target, out var lastVisit) && now - lastVisit < MemoryDuration)
                    continue;

                var score = 4f - length * .2f + ScoreSearchCoverage(raid, target, now)
                    + ScoreSearchSpace(target, target.Position - center.Position, slot)
                    - GetRaidDoorCost(npc, nearby, door, now) * .35f;
                if (score <= bestScore)
                    continue;

                best = target;
                bestScore = score;
            }
        }

        if (best is { } waypoint)
        {
            npc.Comp.PreviousWaypoint = npc.Comp.ExploreTarget;
            npc.Comp.ExploreTarget = waypoint;
            npc.Comp.ExploreBestDistance = xform.Coordinates.TryDistance(EntityManager, waypoint, out var distance)
                ? distance : float.PositiveInfinity;
            npc.Comp.ExploreUntil = now + TimeSpan.FromSeconds(12);
            Consider(ref order, new RaidOrder(RaidIntent.Move, 28, waypoint));
        }
    }

    private bool TryMoveTo(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        EntityCoordinates destination, float range, EntityUid? interactWith = null, float? interactionRange = null)
    {
        if (TerminatingOrDeleted(destination.EntityId) || !_blocker.CanMove(npc))
        {
            StopMoving(npc);
            return false;
        }

        var xform = Transform(npc);
        if (!xform.Coordinates.TryDistance(EntityManager, destination, out var distance))
        {
            StopMoving(npc);
            return false;
        }

        var targetGrid = _transform.GetGrid(destination);
        if (interactWith == null && targetGrid == xform.GridUid && distance <= range
            && _interaction.InRangeUnobstructed(npc, destination, range + .05f))
        {
            StopMoving(npc);
            return true;
        }

        if (TryCrossOpenSpace(npc, xform, targetGrid, raid))
            return false;

        if (npc.Comp.PerformingEva)
            StopMoving(npc);

        if (interactWith is { } target && targetGrid == xform.GridUid)
            SteerToInteraction(npc, xform, target, destination, interactionRange ?? Content.Shared.Interaction.SharedInteractionSystem.InteractionRange);
        else
            FollowRoute(npc, xform, destination, range);
        return false;
    }

    private static readonly Vector2i[] ApproachOffsets =
    {
        new(0, 0), new(1, 0), new(0, 1), new(-1, 0), new(0, -1),
        new(1, 1), new(-1, 1), new(-1, -1), new(1, -1),
    };

    private static bool SameRoutePoint(EntityCoordinates a, EntityCoordinates b, float tolerance)
    {
        return a.EntityId == b.EntityId && Vector2.DistanceSquared(a.Position, b.Position) <= tolerance * tolerance;
    }

    private static void ResetRoute(AutonomousRaiderComponent npc)
    {
        npc.RouteGoal = null;
        npc.ApproachTarget = null;
        npc.ApproachAnchor = null;
        npc.ApproachWaypoint = null;
        npc.NextApproachCheck = TimeSpan.Zero;
        npc.TriedApproaches = 0;
        npc.FallbackWaypoint = null;
        npc.RetryMovementAt = TimeSpan.Zero;
        npc.LastProgress = null;
        npc.NextProgressCheck = TimeSpan.Zero;
        npc.RouteBlockedUntil = TimeSpan.Zero;
        npc.FailedMoves = 0;
    }

    private void SteerToInteraction(Entity<AutonomousRaiderComponent> npc, TransformComponent xform,
        EntityUid target, EntityCoordinates destination, float interactionRange = Content.Shared.Interaction.SharedInteractionSystem.InteractionRange)
    {
        var state = npc.Comp;
        if (state.ApproachTarget != target || state.ApproachAnchor is not { } prior || !SameRoutePoint(prior, destination, .6f))
        {
            ResetRoute(state);
            state.ApproachTarget = target;
            state.ApproachAnchor = destination;
        }

        if (_time.CurTime < state.RetryMovementAt)
            return;

        if (state.ApproachWaypoint is { } cached &&
            cached.TryDistance(EntityManager, xform.Coordinates, out var remaining) && remaining <= .32f)
            state.ApproachWaypoint = null;

        if (state.ApproachWaypoint == null && _time.CurTime >= state.NextApproachCheck && xform.GridUid is { } gridUid &&
            TryComp(gridUid, out MapGridComponent? grid))
        {
            state.NextApproachCheck = _time.CurTime + TimeSpan.FromSeconds(.6);
            var tileIndex = _map.TileIndicesFor(gridUid, grid, destination);
            var shortest = float.PositiveInfinity;
            var selected = -1;
            for (var i = 0; i < ApproachOffsets.Length; i++)
            {
                if ((state.TriedApproaches & (1 << i)) != 0)
                    continue;
                var index = tileIndex + ApproachOffsets[i];
                if (!_map.TryGetTileRef(gridUid, grid, index, out var tile) || !IsOpenRaidFloor(tile))
                    continue;
                var point = _map.GridTileToLocal(gridUid, grid, index);
                if (IsRaidWaypointBlocked(state, point) || !point.TryDistance(EntityManager, xform.Coordinates, out var cost) ||
                    cost <= .32f || cost >= shortest ||
                    !_interaction.InRangeUnobstructed(_transform.ToMapCoordinates(point), target, interactionRange) || IsHazardousAir(point))
                    continue;

                shortest = cost;
                selected = i;
                state.ApproachWaypoint = point;
            }

            if (selected >= 0)
                state.TriedApproaches |= 1 << selected;
            else
            {
                state.FailedTarget = target;
                state.RetryTargetAfter = _time.CurTime + TimeSpan.FromSeconds(10);
                state.RetryMovementAt = _time.CurTime + TimeSpan.FromSeconds(2);
                state.TriedApproaches = 0;
                StopMoving(npc);
                return;
            }
        }

        if (state.ApproachWaypoint is { } waypoint)
            FollowRoute(npc, xform, waypoint, .27f);
        else
            StopMoving(npc);
    }

    private bool IsBlockedStandingTile(EntityUid gridUid, MapGridComponent grid, Vector2i index)
    {
        foreach (var anchored in _map.GetAnchoredEntities(gridUid, grid, index))
        {
            if (TryComp(anchored, out PhysicsComponent? body) && body.CanCollide &&
                (body.CollisionLayer & (int) CollisionGroup.Impassable) != 0)
                return true;
        }
        return false;
    }

    private void FollowRoute(Entity<AutonomousRaiderComponent> npc, TransformComponent xform,
        EntityCoordinates destination, float range)
    {
        var state = npc.Comp;
        if (state.RouteGoal is not { } previous || !SameRoutePoint(previous, destination, .55f))
        {
            state.RouteGoal = destination;
            state.FallbackWaypoint = null;
            state.LastProgress = null;
            state.FailedMoves = 0;
            state.RetryMovementAt = TimeSpan.Zero;
            state.RouteBlockedUntil = TimeSpan.Zero;
            state.NextProgressCheck = TimeSpan.Zero;
        }

        if (_time.CurTime < state.RetryMovementAt || _time.CurTime < state.RouteBlockedUntil)
            return;

        if (range > .3f && destination.TryDistance(EntityManager, xform.Coordinates, out var remaining) && remaining <= range
            && !_interaction.InRangeUnobstructed(npc, destination, range + .05f))
            range = .25f;

        if (state.FallbackWaypoint is { } fallback)
        {
            if (_time.CurTime < state.FallbackUntil && fallback.TryDistance(EntityManager, xform.Coordinates, out var length) && length > .45f)
            {
                destination = fallback;
                range = .35f;
            }
            else
                state.FallbackWaypoint = null;
        }

        var tolerance = Math.Min(.45f, range * .55f);
        if (!TryComp(npc, out NPCSteeringComponent? steering) || !SameRoutePoint(steering.Coordinates, destination, tolerance))
        {
            if (steering != null && steering.Status == SteeringStatus.NoPath)
            {
                _steering.Unregister(npc, steering);
                steering = null;
            }
            steering = _steering.Register(npc, destination, steering);
        }

        steering.RaidDoorCosts = state.RaidDoorCosts;
        steering.Range = range;
        steering.ArriveOnLineOfSight = false;
        CheckMovementProgress(npc, xform, steering);
    }

    private void CheckMovementProgress(Entity<AutonomousRaiderComponent> npc, TransformComponent xform, NPCSteeringComponent steering)
    {
        var state = npc.Comp;
        var now = _time.CurTime;
        var terminal = steering.Status == SteeringStatus.NoPath;
        if (!terminal && now < state.NextProgressCheck)
            return;

        state.NextProgressCheck = now + TimeSpan.FromSeconds(2.5);
        var previous = state.LastProgress;
        state.LastProgress = xform.Coordinates;
        if (!terminal && (previous == null || steering.Pathfind || _raidDoAfter.IsRunning(steering.DoAfterId)
            || (state.DoorBreakTarget != null && now < state.DoorBreakTouch + TimeSpan.FromSeconds(1.6)
                && now < state.DoorBreakProgress + DoorWorkTimeout) ||
            TryComp(npc, out DoAfterComponent? doing) && doing.DoAfters.Count > 0))
            return;

        if (!terminal && previous is { } point && point.TryDistance(EntityManager, xform.Coordinates, out var displacement)
            && displacement > .5f)
        {
            state.FailedMoves = 0;
            return;
        }

        state.FailedMoves = Math.Min(6, state.FailedMoves + 1);
        if (!terminal && state.FailedMoves < 2)
            return;

        if (state.FailedMoves <= 2 && TryUnblockDoor(npc))
        {
            if (!terminal)
            {
                state.FailedMoves = 0;
                return;
            }

            state.RetryMovementAt = now + TimeSpan.FromSeconds(.8);
            StopMoving(npc);
            return;
        }

        QueueCue(state, state.FailedMoves > 2 ? RaidCue.Frustration : RaidCue.Blocked);
        if (state.ApproachWaypoint != null)
        {
            RememberBlockedWaypoint(state, state.ApproachWaypoint.Value, now);
            state.ApproachWaypoint = null;
        }
        else if (state.FallbackWaypoint == null && state.FailedMoves < 3)
        {
            state.FallbackWaypoint = FindStepBack(npc, xform);
            state.FallbackUntil = now + TimeSpan.FromSeconds(3);
        }
        else
            state.FallbackWaypoint = null;

        if (state.FailedMoves >= 3)
        {
            if (state.RouteGoal is { } goal)
                RememberBlockedWaypoint(state, goal, now);
            state.RouteBlockedUntil = now + TimeSpan.FromSeconds(8);
            if (state.Target is { } target)
            {
                state.FailedTarget = target;
                state.RetryTargetAfter = now + TimeSpan.FromSeconds(10);
            }
        }

        state.ExploreUntil = now;
        state.NextDecision = now;
        state.RetryMovementAt = now + TimeSpan.FromSeconds(Math.Min(2, state.FailedMoves * .35));
        StopMoving(npc);
    }

    private EntityCoordinates? FindStepBack(EntityUid uid, TransformComponent xform)
    {
        if (!TryComp(xform.GridUid, out MapGridComponent? grid))
            return null;

        var gridUid = xform.GridUid.Value;
        var index = _map.TileIndicesFor(gridUid, grid, xform.Coordinates);
        var embedded = IsBlockedStandingTile(gridUid, grid, index);
        var position = _transform.WithEntityId(xform.Coordinates, gridUid).Position;
        TryComp(uid, out AutonomousRaiderComponent? state);
        var best = float.NegativeInfinity;
        EntityCoordinates? selected = null;
        for (var x = -2; x <= 2; x++)
        {
            for (var y = -2; y <= 2; y++)
            {
                var offset = new Vector2i(x, y);
                if (offset.LengthSquared == 0 || embedded && offset.LengthSquared != 1
                    || !_map.TryGetTileRef(gridUid, grid, index + offset, out var tile) || !IsOpenRaidFloor(tile))
                    continue;

                var point = _map.GridTileToLocal(gridUid, grid, index + offset);
                if ((!embedded && !_interaction.InRangeUnobstructed(uid, point, 4f, CollisionGroup.MobMask))
                    || IsHazardousAir(point))
                    continue;

                var score = -Vector2.DistanceSquared(position, point.Position);
                if (state != null)
                {
                    if (IsRaidWaypointBlocked(state, point))
                        continue;
                    if (state.Visited.TryGetValue(point, out var seenAt) && _time.CurTime - seenAt < TimeSpan.FromSeconds(6))
                        score -= 4f;
                }

                if (score <= best)
                    continue;
                best = score;
                selected = point;
            }
        }

        return selected;
    }

    internal void StopMoving(EntityUid uid)
    {
        _steering.Unregister(uid);
        if (TryComp(uid, out AutonomousRaiderComponent? npc) && npc.PerformingEva)
        {
            npc.PerformingEva = false;
            if (Transform(uid).GridUid != null)
                EndRaidEva(uid, npc);
            if (TryComp(uid, out InputMoverComponent? mover))
            {
                mover.CurTickSprintMovement = Vector2.Zero;
                mover.CurTickWalkMovement = Vector2.Zero;
            }
        }
    }

    private void CancelPull(EntityUid uid)
    {
        if (TryComp(uid, out PullerComponent? puller) && TryComp(puller.Pulling, out PullableComponent? pulled))
            _pulling.TryStopPull(puller.Pulling.Value, pulled, uid);
    }
}
