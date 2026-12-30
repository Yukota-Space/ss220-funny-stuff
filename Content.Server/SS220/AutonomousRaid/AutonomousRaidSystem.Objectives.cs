// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Content.Server.GameTicking;
using Content.Server.Nuke;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.RoundEnd;
using Content.Shared.Access.Systems;
using Content.Shared.Emag.Components;
using Content.Shared.DoAfter;
using Content.Shared.Damage.Systems;
using Content.Shared.Item;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Lock;
using Content.Shared.Storage;
using Content.Shared.Strip.Components;
using Content.Shared.Wieldable.Components;
using Content.Shared.Maps;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Nuke;
using Content.Shared.Objectives.Components;
using Content.Shared.Pinpointer;
using Content.Shared.Physics;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.Storage.Components;
using Robust.Shared.Map;
using Robust.Shared.Random;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Shapes;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private RoundEndSystem _roundEnd = default!;
    [Dependency] private ApcSystem _apc = default!;
    [Dependency] private AccessReaderSystem _access = default!;
    [Dependency] private LockSystem _nuclearLocks = default!;
    [Dependency] private TurfSystem _turfs = default!;

    private void InitializeObjectives()
    {
        SubscribeLocalEvent<NukeExplodedEvent>(OnNukeExploded);
        SubscribeLocalEvent<BloodlineTargetComponent, DamageChangedEvent>(OnBloodlineDamage);
        SubscribeLocalEvent<BloodlineTargetComponent, ComponentShutdown>(OnBloodlineTargetShutdown);
        SubscribeLocalEvent<RoundEndTextAppendEvent>(OnRoundEndText);
    }

    private bool TrySelectMission(EntityUid? bomb, float difficulty, RaidMission? requestedMission, [NotNullWhen(true)] out RaidMissionPrototype? mission)
    {
        mission = null;
        var total = 0f;
        foreach (var candidate in _prototypes.EnumeratePrototypes<RaidMissionPrototype>())
        {
            if (candidate.MinimumDifficulty > difficulty || candidate.Weight <= 0
                || candidate.Kind is not (RaidMission.Nuclear or RaidMission.Assault or RaidMission.Bloodline)
                || candidate.Kind == RaidMission.Bloodline && requestedMission != RaidMission.Bloodline
                || requestedMission != null && candidate.Kind != requestedMission
                || candidate.Kind == RaidMission.Nuclear && bomb == null)
                continue;

            total += candidate.Weight;
            if (_random.Prob(candidate.Weight / total))
                mission = candidate;
        }

        return mission != null;
    }

    private bool IsObjectiveEntity(AutonomousRaidComponent raid, EntityUid candidate)
    {
        return raid.Mission.Kind switch
        {
            RaidMission.Nuclear => candidate == raid.NuclearDisk || candidate == raid.Bomb,
            RaidMission.Assault => IsAssaultTarget(candidate),
            RaidMission.Bloodline => IsBloodlineTarget(candidate),
            RaidMission.Sabotage => HasComp<ApcComponent>(candidate),
            RaidMission.Theft => TryComp(candidate, out StealTargetComponent? steal) && steal.StealGroup == raid.Mission.TheftGroup,
            _ => false,
        };
    }

    private RaidOrder FindMissionOrder(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, TimeSpan now)
    {
        if (raid.Mission.Kind == RaidMission.Bloodline)
            return FindBloodlineOrder(npc, raid, xform, now);

        if (raid.Mission.Kind == RaidMission.Assault)
            return FindAssaultOrder(npc, raid, xform, now);

        if (raid.Mission.Kind == RaidMission.Nuclear)
            return FindNuclearOrder(npc, raid, xform, now);

        var order = default(RaidOrder);
        foreach (var (candidate, observation) in npc.Comp.Observations)
        {
            if (now - observation.SeenAt > MemoryDuration || TerminatingOrDeleted(candidate)
                || !IsObjectiveEntity(raid, candidate) || candidate == raid.Bomb
                || candidate == npc.Comp.FailedTarget && now < npc.Comp.RetryTargetAfter)
                continue;

            if (!xform.Coordinates.TryDistance(EntityManager, observation.Position, out var distance))
                continue;

            if (raid.Mission.Kind == RaidMission.Sabotage)
            {
                if (raid.DisabledEquipment.Contains(candidate) || !TryComp(candidate, out ApcComponent? apc) || !apc.MainBreakerEnabled)
                    continue;

                var emag = SelectEmag(npc);
                if (emag != null || _access.IsAllowed(npc, candidate))
                {
                    var score = (npc.Owner == raid.MissionActor ? 79f : 65f) - distance * .25f;
                    if (npc.Comp.Target != candidate && IsBeingServiced(raid, npc, candidate))
                        score -= 8f;

                    Consider(ref order, new RaidOrder(RaidIntent.Use, score, observation.Position, candidate, emag));
                }

                continue;
            }

            if (raid.Payload != null || _containers.IsEntityInContainer(candidate) || !HasComp<ItemComponent>(candidate))
                continue;

            Consider(ref order, new RaidOrder(RaidIntent.Use, 79 - distance * .25f,
                observation.Position, candidate));
        }

        if (order.Score > 0)
            return order;

        if (raid.MissionActor != npc.Owner && npc.Comp.Role != RaidRole.Scout)
            return order;

        if (raid.Payload == null && (raid.Mission.Kind == RaidMission.Nuclear || raid.Mission.TheftGroup?.Id == "NukeDisk")
            && TryFollowPinpointer(npc, xform, out var point))
            return new RaidOrder(RaidIntent.Move, 43, point);

        if (raid.SearchArea is { } area && xform.Coordinates.TryDistance(EntityManager, area, out var remaining) && remaining > 5.5f
            && (npc.Comp.FailedMoves < 2 || now >= npc.Comp.RetryTargetAfter))
            return new RaidOrder(RaidIntent.Move, 39, area);

        if (raid.Mission.Kind == RaidMission.Sabotage)
            return order;

        foreach (var (candidate, observation) in npc.Comp.Observations)
        {
            if (now - observation.SeenAt > TimeSpan.FromSeconds(7)
                || !TryComp(candidate, out EntityStorageComponent? locker) || locker.Open
                || candidate == npc.Comp.FailedTarget && now < npc.Comp.RetryTargetAfter)
                continue;

            if (!xform.Coordinates.TryDistance(EntityManager, observation.Position, out var distance))
                continue;

            var nearSearchArea = raid.SearchArea is { } search
                && observation.Position.TryDistance(EntityManager, search, out var offset) && offset < 7f;
            Consider(ref order, new RaidOrder(RaidIntent.Loot, (nearSearchArea ? 51 : 31) - distance * .25f,
                observation.Position, candidate, SelectEmag(npc)));
        }

        return order;
    }

    private const float NuclearGoalPriority = 96f;
    private const float NuclearFightPriority = 97f;
    private static readonly TimeSpan NuclearActorStall = TimeSpan.FromSeconds(15);

    private bool IsNuclearDiskDefender(AutonomousRaidComponent raid, EntityUid target)
    {
        return raid.Mission.Kind == RaidMission.Nuclear && raid.Phase == RaidPhase.Active
            && raid.NuclearDisk != null && raid.NuclearAccessTarget == target && raid.Payload == null
            && !HasComp<AutonomousRaiderComponent>(target) && (_mobState.IsAlive(target) || _mobState.IsCritical(target));
    }

    private RaidOrder FindNuclearOrder(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, TimeSpan now)
    {
        if (raid.Bomb is not { } bomb || TerminatingOrDeleted(bomb))
            return default;

        if (raid.NuclearDisk is not { } disk || TerminatingOrDeleted(disk))
        {
            if ((npc.Owner == raid.MissionActor || npc.Comp.Role == RaidRole.Scout)
                && TryFollowPinpointer(npc, xform, out var signal))
                return new RaidOrder(RaidIntent.Move, 83f, signal);

            return default;
        }

        var assigned = raid.MissionActor == npc.Owner && raid.NuclearLeaseActor == npc.Owner;
        if (IsPersonalItem(npc, disk) || assigned && IsDiskInBomb(bomb, disk))
            return ScoreNuclearDelivery(npc, raid, xform, bomb, disk, now);

        if (raid.NuclearAccessTarget is not { } target || raid.NuclearAccessPosition is not { } position
            || TerminatingOrDeleted(target) || !xform.Coordinates.TryDistance(EntityManager, position, out _))
            return default;

        var defended = IsNuclearDiskDefender(raid, target);
        if (defended && npc.Comp.VisibleHostiles.Contains(target))
            return new RaidOrder(RaidIntent.Fight, NuclearFightPriority, position, target);

        if (assigned && target != npc.Owner && (target != npc.Comp.FailedTarget || now >= npc.Comp.RetryTargetAfter))
        {
            if (defended)
                return new RaidOrder(RaidIntent.Move, NuclearGoalPriority, position, target);

            return new RaidOrder(RaidIntent.Use, NuclearGoalPriority, position, target, disk);
        }

        return ScoreNuclearEscort(npc, raid, xform, position, now);
    }

    private readonly HashSet<EntityCoordinates> _occupiedEscortGoals = new();

    private RaidOrder ScoreNuclearEscort(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, EntityCoordinates objective, TimeSpan now)
    {
        if (!IsOnAssaultStation(raid, npc.Owner) || xform.GridUid is not { } gridUid
            || !TryComp(gridUid, out MapGridComponent? grid))
            return default;

        var index = Math.Max(0, raid.Members.IndexOf(npc.Owner));
        var state = npc.Comp;
        var focus = objective;
        if (index % 5 == 0 && raid.NuclearLeaseActor is { } actor && actor != npc.Owner
            && IsOperative(actor) && Transform(actor).GridUid == gridUid)
            focus = ContactPosition(Transform(actor));

        if (focus.EntityId != gridUid)
            return default;

        _occupiedEscortGoals.Clear();
        foreach (var member in raid.Members)
        {
            if (member != npc.Owner && TryComp(member, out AutonomousRaiderComponent? ally)
                && ally.Intent == RaidIntent.Move && ally.Target == raid.NuclearLeaseActor
                && ally.EscortGoal is { } reserved && ally.Destination == reserved && reserved.EntityId == gridUid
                && IsOperative(member))
                _occupiedEscortGoals.Add(reserved);
        }

        if (state.EscortGoal is { } previous && state.EscortAnchor is { } anchor
            && SameRoutePoint(anchor, focus, 1.65f) && !_occupiedEscortGoals.Contains(previous)
            && !IsRaidWaypointBlocked(state, previous) && CasualtyFloorSafe(previous))
            return new RaidOrder(RaidIntent.Move, 62f, previous, raid.NuclearLeaseActor);

        var start = _transform.WithEntityId(xform.Coordinates, gridUid);
        var center = _map.TileIndicesFor(gridUid, grid, focus);
        var slot = SearchSlot(npc.Owner, raid);
        var preferredRadius = 2 + index / SearchDirections.Length % 3;
        var best = float.NegativeInfinity;
        EntityCoordinates? selected = null;
        ReadSquadContacts(npc, raid, now);
        for (var ring = 0; ring < 4; ring++)
        {
            var radius = 2 + (preferredRadius - 2 + ring) % 4;
            for (var i = 0; i < SearchDirections.Length; i++)
            {
                var heading = SearchDirections[(slot + i) % SearchDirections.Length];
                var point = _map.GridTileToLocal(gridUid, grid, center + heading * radius);
                if (_occupiedEscortGoals.Contains(point) || IsRaidWaypointBlocked(state, point))
                    continue;

                var score = ScoreSearchSpace(point, point.Position - focus.Position, slot)
                    - Math.Abs(radius - preferredRadius) * .8f
                    - Vector2.Distance(start.Position, point.Position) * .12f;
                if (score <= best || !CasualtyFloorSafe(point))
                    continue;

                best = score;
                selected = point;
            }
        }

        state.EscortGoal = selected;
        state.EscortAnchor = focus;
        return selected is { } goal ? new RaidOrder(RaidIntent.Move, 62f, goal, raid.NuclearLeaseActor) : default;
    }

    private void UpdateNuclearKnowledge(AutonomousRaidComponent raid, TimeSpan now)
    {
        if (raid.Bomb is not { } bomb || TerminatingOrDeleted(bomb))
            return;

        if (raid.NuclearDisk is not { } disk || TerminatingOrDeleted(disk))
            raid.NuclearDisk = FindStationDisk(raid, bomb);

        var previousPayload = raid.Payload;
        raid.Payload = null;
        if (raid.NuclearDisk is not { } tracked || TerminatingOrDeleted(tracked)
            || !TryGetRaidItemAccess(tracked, out var target, out var item, out _)
            || !TryGetNuclearTargetPosition(target, out var position))
        {
            raid.NuclearAccessTarget = null;
            raid.NuclearAccessItem = null;
            raid.NuclearAccessPosition = null;
            return;
        }

        if (raid.NuclearAccessTarget != target || raid.NuclearAccessItem != item)
        {
            raid.NuclearActorRetryUntil.Clear();
            raid.NuclearLeaseActor = null;
        }

        raid.NuclearAccessTarget = target;
        raid.NuclearAccessItem = item;
        raid.NuclearAccessPosition = position;

        if (raid.HostageCaptive == target && IsNuclearDiskDefender(raid, target))
            ReleaseHostageState(raid);

        if (IsDiskInBomb(bomb, tracked))
            raid.Payload = tracked;
        else if (raid.Members.Contains(target) && IsOperative(target) && IsPersonalItem(target, tracked))
        {
            raid.Payload = tracked;
            if (previousPayload != tracked && TryComp(target, out AutonomousRaiderComponent? carrier))
                QueueCue(carrier, RaidCue.FoundObjective, tracked);

            if (raid.NuclearLeaseActor != target)
                AssignNuclearActor(raid, target, position, now);
            return;
        }

        if (raid.NuclearLeaseActor is { } actor && raid.MissionActor == actor
            && IsOperative(actor) && TryComp(actor, out AutonomousRaiderComponent? assigned)
            && Transform(actor).Coordinates.TryDistance(EntityManager, position, out var distance))
        {
            if (assigned.Target == target && (assigned.Intent == RaidIntent.Fight && IsNuclearDiskDefender(raid, target)
                && assigned.VisibleHostiles.Contains(target)
                || TryComp(actor, out DoAfterComponent? doing) && doing.DoAfters.Count > 0))
            {
                raid.NuclearActorProgressAt = now;
                return;
            }

            var coordinates = Transform(actor).Coordinates;
            var towing = CompOrNull<PullerComponent>(actor)?.Pulling == bomb;
            if (towing && assigned.Destination is { } plantGoal
                && coordinates.TryDistance(EntityManager, plantGoal, out var plantDistance))
                distance = plantDistance;

            var moved = raid.NuclearActorPosition is { } previous
                && previous.TryDistance(EntityManager, coordinates, out var displacement) && displacement >= 1.25f;
            var routeAdvanced = false;
            if (TryComp(actor, out Content.Server.NPC.Components.NPCSteeringComponent? steering)
                && steering.CurrentPath.Count > 0 && assigned.WatchdogDetour == null
                && (assigned.Target == target || towing))
            {
                var remaining = steering.CurrentPath.Count;
                if (raid.NuclearPathGoal is not { } lastGoal || !SameRoutePoint(lastGoal, steering.Coordinates, .7f))
                {
                    raid.NuclearPathGoal = steering.Coordinates;
                    raid.NuclearPathRemaining = remaining;
                }
                else if (moved && remaining < raid.NuclearPathRemaining)
                {
                    routeAdvanced = true;
                    raid.NuclearPathRemaining = remaining;
                }
            }

            var doorWork = assigned.DoorBreakTarget != null && now < assigned.DoorBreakTouch + TimeSpan.FromSeconds(1.6)
                && now < assigned.DoorBreakProgress + DoorWorkTimeout;
            if (distance + .75f < raid.NuclearActorDistance || towing && moved || routeAdvanced || doorWork)
            {
                raid.NuclearActorDistance = towing ? distance : Math.Min(raid.NuclearActorDistance, distance);
                raid.NuclearActorPosition = coordinates;
                raid.NuclearActorProgressAt = now;
            }

            var blocked = assigned.FailedTarget == target && now < assigned.RetryTargetAfter;
            if (!blocked && now < raid.NuclearActorProgressAt + NuclearActorStall)
                return;

            raid.NuclearActorRetryUntil[actor] = now + NuclearActorStall;
            if (towing)
                CancelPull(actor);
        }

        EntityUid? closest = null;
        var best = float.PositiveInfinity;
        foreach (var member in raid.Members)
        {
            if (!IsOperative(member) || !TryComp(member, out AutonomousRaiderComponent? state)
                || raid.NuclearActorRetryUntil.TryGetValue(member, out var retry) && now < retry
                || state.FailedTarget == target && now < state.RetryTargetAfter
                || !Transform(member).Coordinates.TryDistance(EntityManager, position, out var candidateDistance))
                continue;

            if (Transform(member).GridUid != _transform.GetGrid(position))
                candidateDistance += 30f;

            if (member == raid.Pilot && raid.Members.Count >= 4)
                candidateDistance += 20f;

            if (state.RecoveringFromFall || state.NeedsAir)
                candidateDistance += 20f;

            if (TryComp(target, out LockComponent? locked) && locked.Locked && locked.UseAccess
                && !_access.IsAllowed(member, target) && !CanPresentRaidAccessCard((member, state), target)
                && SelectEmag((member, state)) == null)
                candidateDistance += 40f;

            if (candidateDistance < best)
            {
                closest = member;
                best = candidateDistance;
            }
        }

        if (closest is { } replacement)
            AssignNuclearActor(raid, replacement, position, now);
        else
            raid.NuclearLeaseActor = null;
    }

    private EntityUid? FindStationDisk(AutonomousRaidComponent raid, EntityUid bomb)
    {
        if (_slots.GetItemOrNull(bomb, SharedNukeComponent.NukeDiskSlotId) is { } inserted
            && HasComp<NukeDiskComponent>(inserted))
            return inserted;

        if (!TryComp(raid.StationGrid, out TransformComponent? station))
            return null;

        var query = EntityQueryEnumerator<NukeDiskComponent, TransformComponent>();
        EntityUid? selected = null;
        var best = int.MaxValue;
        while (query.MoveNext(out var candidate, out _, out var transform))
        {
            if (TerminatingOrDeleted(candidate) || transform.MapID != station.MapID)
                continue;

            var score = transform.GridUid == raid.StationGrid ? 0
                : _station.GetOwningStation(candidate) == raid.Station ? 1 : 2;
            if (score > best || score == best && selected is { } previous && candidate.Id >= previous.Id)
                continue;

            selected = candidate;
            best = score;
        }

        return selected;
    }

    private bool TryGetNuclearTargetPosition(EntityUid target, out EntityCoordinates position)
    {
        position = default;
        if (TerminatingOrDeleted(target) || !TryComp(target, out TransformComponent? xform))
            return false;

        position = xform.Coordinates;
        if (xform.GridUid is { } grid)
            position = _transform.ToCoordinates(grid, _transform.GetMapCoordinates(target));

        return true;
    }

    private void AssignNuclearActor(AutonomousRaidComponent raid, EntityUid actor, EntityCoordinates position, TimeSpan now)
    {
        var coordinates = Transform(actor).Coordinates;
        raid.MissionActor = actor;
        raid.NuclearLeaseActor = actor;
        raid.NuclearPathGoal = null;
        raid.NuclearPathRemaining = 0;
        raid.NuclearActorPosition = coordinates;
        raid.NuclearActorProgressAt = now;
        raid.NuclearActorDistance = coordinates.TryDistance(EntityManager, position, out var distance)
            ? distance : float.PositiveInfinity;
    }

    private bool TryGetRaidItemAccess(EntityUid disk, out EntityUid target, out EntityUid item, out string? slot)
    {
        target = disk;
        item = disk;
        slot = null;
        for (var depth = 0; depth < 12; depth++)
        {
            if (TerminatingOrDeleted(target))
                return false;

            if (!_containers.TryGetContainingContainer(target, out var container))
                return true;

            item = target;
            target = container.Owner;
            slot = container.ID;
            if (target == item)
                return false;
        }

        return false;
    }

    private bool PrepareRaidLootHand(Entity<AutonomousRaiderComponent> npc, EntityUid? keep = null)
    {
        if (TryFreeCombatHand(npc, keep) && SelectFreeRaidHand(npc))
            return true;

        if (keep == null)
            return false;

        foreach (var held in _hands.EnumerateHeld(npc.Owner))
        {
            if (held != keep && _hands.TryDrop(npc.Owner, held))
                return SelectFreeRaidHand(npc);
        }

        return false;
    }

    private void AcquireNuclearDisk(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, EntityUid target, EntityUid disk)
    {
        if (raid.NuclearDisk != disk || raid.MissionActor != npc.Owner || !CanStartAction(npc)
            || !TryGetRaidItemAccess(disk, out var current, out var item, out var slot)
            || current != target || target == npc.Owner || !_blocker.CanInteract(npc.Owner, target)
            || !_interaction.InRangeUnobstructed(npc.Owner, target))
            return;

        if (target == disk)
        {
            if (PrepareRaidLootHand(npc) && TryPrepareHand(npc, disk) && IsPersonalItem(npc, disk))
            {
                raid.Payload = disk;
                QueueCue(npc.Comp, RaidCue.FoundObjective, disk);
                if (!_inventory.TryEquip(npc, disk, "pocket2", silent: true))
                    TryStow(npc, disk);
            }
            else
                DelayNuclearAttempt(npc.Comp, target);

            return;
        }

        if (IsNuclearDiskDefender(raid, target))
        {
            npc.Comp.NextDecision = _time.CurTime;
            return;
        }

        if (HasComp<StrippableComponent>(target))
        {
            if (!TryStartRaidStrip(npc, target, item))
                DelayNuclearAttempt(npc.Comp, target);

            return;
        }

        if (TryComp(target, out EntityStorageComponent? locker))
        {
            if (!locker.Open && PrepareRaidLootHand(npc))
            {
                if (TryComp(target, out LockComponent? lockerLock) && lockerLock.Locked
                    && (_access.IsAllowed(npc, target) || TryPresentRaidAccessCard(npc, target))
                    && _nuclearLocks.TryUnlock(target, npc, lockerLock))
                    return;

                if (_entityStorage.TryOpenStorage(npc, target, silent: true))
                    return;

                if (SelectEmag(npc) is { } emag && TryPrepareHand(npc, emag))
                {
                    _interaction.UserInteraction(npc, Transform(target).Coordinates, target);
                    if (!TryComp(target, out LockComponent? afterEmag) || !afterEmag.Locked)
                        return;
                }
            }

            DelayNuclearAttempt(npc.Comp, target);
            return;
        }

        if (TryComp(target, out StorageComponent? storage) && storage.Container.Contains(item))
        {
            if (!PrepareRaidLootHand(npc) || !_blocker.CanInteract(npc.Owner, item))
            {
                DelayNuclearAttempt(npc.Comp, target);
                return;
            }

            var attempt = new StorageInteractAttemptEvent(npc.Owner, true);
            RaiseLocalEvent(target, ref attempt);
            if (!attempt.Cancelled && (!TryComp(target, out LockComponent? itemLock) || !itemLock.Locked))
            {
                if (!_hands.TryPickupAnyHand(npc, item))
                    DelayNuclearAttempt(npc.Comp, target);
            }
            else if (SelectEmag(npc) is { } emag && TryPrepareHand(npc, emag))
            {
                _interaction.UserInteraction(npc, Transform(target).Coordinates, target);
                DelayNuclearAttempt(npc.Comp, target);
            }
            else
                DelayNuclearAttempt(npc.Comp, target);

            return;
        }

        if (slot == null || !HasComp<ItemSlotsComponent>(target) || !_slots.TryGetSlot(target, slot, out var itemSlot)
            || itemSlot.Item != item || !PrepareRaidLootHand(npc) || !_slots.TryEjectToHands(target, itemSlot, npc))
            DelayNuclearAttempt(npc.Comp, target);
    }

    private void DelayNuclearAttempt(AutonomousRaiderComponent npc, EntityUid target)
    {
        npc.FailedTarget = target;
        npc.RetryTargetAfter = _time.CurTime + TimeSpan.FromSeconds(6);
    }

    private bool IsBeingServiced(AutonomousRaidComponent raid, EntityUid self, EntityUid target)
    {
        foreach (var member in raid.Members)
        {
            if (member != self && TryComp(member, out AutonomousRaiderComponent? other)
                && other.Intent == RaidIntent.Use && other.Target == target && _mobState.IsAlive(member))
                return true;
        }

        return false;
    }

    private EntityUid? SelectEmag(Entity<AutonomousRaiderComponent> npc)
    {
        foreach (var item in npc.Comp.Inventory)
        {
            if (HasComp<EmagComponent>(item) && IsPersonalItem(npc, item))
                return item;
        }

        return null;
    }

    private bool TryFollowPinpointer(Entity<AutonomousRaiderComponent> npc, TransformComponent xform, out EntityCoordinates point)
    {
        point = default;
        if (!TryComp(xform.GridUid, out MapGridComponent? grid))
            return false;

        foreach (var item in npc.Comp.Inventory)
        {
            if (!TryComp(item, out PinpointerComponent? pointer) || !IsPersonalItem(npc, item))
                continue;

            if (!pointer.IsActive)
            {
                if (CanStartAction(npc) && _time.CurTime >= npc.Comp.NextAction && TryPrepareHand(npc, item))
                {
                    _hands.TryUseItemInHand(npc);
                    npc.Comp.NextAction = _time.CurTime + TimeSpan.FromSeconds(1.5);
                }

                return false;
            }

            if (!pointer.HasTarget || pointer.DistanceToTarget is Distance.Unknown or Distance.Reached)
                return false;

            var uid = xform.GridUid.Value;
            var arrow = pointer.ArrowAngle;
            var direction = (-_transform.GetWorldRotation(uid)).RotateVec(arrow.ToWorldVec());
            var position = _transform.ToCoordinates(uid, _transform.GetMapCoordinates(npc)).Position;
            var perpendicular = new Vector2(-direction.Y, direction.X);
            var side = (npc.Owner.Id & 1) == 0 ? 1f : -1f;
            for (var turn = 0; turn < 3; turn++)
            {
                var heading = turn == 0 ? direction
                    : Vector2.Normalize(direction + perpendicular * (turn == 1 ? side : -side));
                for (var step = 6; step >= 2; step -= 2)
                {
                    var candidate = new EntityCoordinates(uid, position + heading * step);
                    if (!_map.TryGetTileRef(uid, grid, candidate, out var tile) || !IsOpenRaidFloor(tile))
                        continue;

                    var center = _map.GridTileToLocal(uid, grid, tile.GridIndices);
                    if (IsHazardousAir(center) || !_interaction.InRangeUnobstructed(npc, center, 7f)
                        || npc.Comp.Visited.TryGetValue(center, out var seenAt) && _time.CurTime - seenAt < MemoryDuration)
                        continue;

                    point = center;
                    return true;
                }
            }

            return false;
        }

        return false;
    }

    private bool IsOpenRaidFloor(TileRef tile)
    {
        return !tile.Tile.IsEmpty && !_turfs.IsTileBlocked(tile, CollisionGroup.MobMask);
    }

    private void LocateDepartment(AutonomousRaidComponent raid)
    {
        if (raid.Mission.Landmark is not { } landmark || !TryComp(raid.StationGrid, out NavMapComponent? map)
            || !TryComp(raid.StationGrid, out MapGridComponent? grid))
            return;

        var name = Loc.GetString(landmark);
        foreach (var beacon in map.Beacons.Values)
        {
            if (!string.Equals(beacon.Text, name, StringComparison.OrdinalIgnoreCase))
                continue;

            var origin = _map.TileIndicesFor(raid.StationGrid, grid, new EntityCoordinates(raid.StationGrid, beacon.Position));
            var best = int.MaxValue;
            for (var x = -2; x <= 2; x++)
            {
                for (var y = -2; y <= 2; y++)
                {
                    var distance = x * x + y * y;
                    var index = origin + new Vector2i(x, y);
                    if (distance >= best || !_map.TryGetTileRef(raid.StationGrid, grid, index, out var tile)
                        || !IsOpenRaidFloor(tile))
                        continue;

                    var center = _map.GridTileToLocal(raid.StationGrid, grid, index);
                    if (IsHazardousAir(center))
                        continue;

                    raid.SearchArea = center;
                    best = distance;
                }
            }

            if (best != int.MaxValue)
                return;
        }
    }

    private void RunMissionAction(Entity<AutonomousRaiderComponent> npc, Entity<AutonomousRaidComponent> raid, EntityUid target, EntityUid? tool)
    {
        if (raid.Comp.Phase != RaidPhase.Active)
            return;

        if (raid.Comp.Mission.Kind == RaidMission.Bloodline)
        {
            RunBloodlineAction(npc, raid, target);
            return;
        }

        if (raid.Comp.Mission.Kind == RaidMission.Assault)
        {
            RunAssaultAction(npc, raid, target, tool);
            return;
        }

        if (raid.Comp.Mission.Kind == RaidMission.Nuclear)
        {
            if (target == raid.Comp.Bomb)
                RunNukeControls(npc, raid.Comp, target, tool);
            else if (tool is { } disk)
                AcquireNuclearDisk(npc, raid.Comp, target, disk);
            return;
        }

        if (!IsObjectiveEntity(raid.Comp, target))
            return;

        if (raid.Comp.Mission.Kind == RaidMission.Sabotage)
        {
            if (!TryComp(target, out ApcComponent? apc) || !apc.MainBreakerEnabled || raid.Comp.DisabledEquipment.Contains(target))
                return;

            if (!_access.IsAllowed(npc, target) && tool is { } emag && TryPrepareHand(npc, emag))
                _interaction.UserInteraction(npc, Transform(target).Coordinates, target);

            var attempt = new ApcToggleMainBreakerAttemptEvent(false);
            RaiseLocalEvent(target, ref attempt);
            if (!_access.IsAllowed(npc, target) || attempt.Cancelled)
            {
                npc.Comp.FailedTarget = target;
                npc.Comp.RetryTargetAfter = _time.CurTime + TimeSpan.FromSeconds(17);
                return;
            }

            _apc.ApcToggleBreaker(target, apc, user: npc);
            if (!apc.MainBreakerEnabled && raid.Comp.DisabledEquipment.Add(target))
            {
                raid.Comp.SabotagedCount++;
                QueueCue(npc.Comp, RaidCue.FoundObjective, target);
            }

            return;
        }

        if (raid.Comp.Payload != null || !TryPrepareHand(npc, target))
            return;

        raid.Comp.Payload = target;
        raid.Comp.MissionActor = npc;
        QueueCue(npc.Comp, RaidCue.FoundObjective, target);
        if (!_inventory.TryEquip(npc, target, "pocket2", silent: true))
            TryStow(npc, target);
        if (raid.Comp.Mission.Kind == RaidMission.Theft)
            BeginExtraction(raid.Comp, _time.CurTime);
    }

    private RaidOrder ScoreNuclearDelivery(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, EntityUid bomb, EntityUid disk, TimeSpan now)
    {
        if (!TryComp(bomb, out NukeComponent? nuke) || nuke.Status == NukeStatus.ARMED)
            return default;

        var bombTransform = Transform(bomb);
        var useBomb = new RaidOrder(RaidIntent.Use, NuclearGoalPriority, ContactPosition(bombTransform), bomb, disk);
        if (!IsDiskInBomb(bomb, disk) || CompOrNull<PullerComponent>(npc)?.Pulling != bomb
            || bombTransform.GridUid == raid.StationGrid && CanPlant(bombTransform.Coordinates, nuke))
            return useBomb;

        if (!TryComp(raid.StationGrid, out MapGridComponent? stationGrid))
            return useBomb;

        var onStation = xform.GridUid == raid.StationGrid;
        var interior = new EntityCoordinates(raid.StationGrid, stationGrid.LocalAABB.Center);
        var searchOrigin = onStation ? ContactPosition(xform) : raid.StationRendezvous ?? interior;

        if (raid.SabotageSite is { } site && (IsRaidWaypointBlocked(npc.Comp, site)
            || onStation && xform.Coordinates.TryDistance(EntityManager, site, out var distance) && distance < 1.1f))
            raid.SabotageSite = null;

        if (raid.SabotageSite == null && now >= raid.NextNuclearPlantSearch)
        {
            raid.NextNuclearPlantSearch = now + TimeSpan.FromSeconds(1);
            var bombPosition = ContactPosition(bombTransform);
            raid.SabotageSite = FindNuclearPlantSite(npc.Comp, raid, searchOrigin, bombPosition, nuke)
                ?? FindNuclearPlantSite(npc.Comp, raid, interior, bombPosition, nuke);
        }

        return new RaidOrder(RaidIntent.Move, NuclearGoalPriority, raid.SabotageSite ?? searchOrigin, bomb, disk);
    }

    private EntityCoordinates? FindNuclearPlantSite(AutonomousRaiderComponent state, AutonomousRaidComponent raid,
        EntityCoordinates origin, EntityCoordinates bomb, NukeComponent nuke)
    {
        if (origin.EntityId != raid.StationGrid || !TryComp(raid.StationGrid, out MapGridComponent? grid))
            return null;

        var relativeBomb = _transform.WithEntityId(bomb, origin.EntityId).Position;
        var away = origin.Position - relativeBomb;
        var heading = away.LengthSquared() > .04f ? Vector2.Normalize(away) : Vector2.Zero;
        var index = _map.TileIndicesFor(raid.StationGrid, grid, origin);
        var best = float.PositiveInfinity;
        EntityCoordinates? selected = null;
        for (var radius = 2; radius <= 12; radius += radius < 5 ? 2 : 4)
        {
            foreach (var direction in SearchDirections)
            {
                var tileIndex = index + direction * radius;
                var point = _map.GridTileToLocal(raid.StationGrid, grid, tileIndex);
                var delta = point.Position - origin.Position;
                var score = delta.Length() - Vector2.Dot(Vector2.Normalize(delta), heading) * 2.5f;
                if (score >= best || IsRaidWaypointBlocked(state, point)
                    || !_map.TryGetTileRef(raid.StationGrid, grid, tileIndex, out var tile) || !IsOpenRaidFloor(tile)
                    || !CanPlant(point, nuke))
                    continue;

                best = score;
                selected = point;
            }

            if (selected != null && best <= radius)
                break;
        }

        return selected;
    }

    private bool CanPlant(EntityCoordinates position, NukeComponent nuke)
    {
        if (_transform.GetGrid(position) is not { } gridUid || !TryComp(gridUid, out MapGridComponent? grid))
            return false;

        var world = _transform.ToMapCoordinates(position).Position;
        foreach (var tile in _map.GetTilesIntersecting(gridUid, grid, new Circle(world, nuke.RequiredFloorRadius), false))
        {
            if (_turfs.IsSpace(tile))
                return false;
        }

        return true;
    }

    private bool IsDiskInBomb(EntityUid bomb, EntityUid disk)
    {
        return _slots.GetItemOrNull(bomb, SharedNukeComponent.NukeDiskSlotId) == disk;
    }

    private void RunNukeControls(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, EntityUid bomb, EntityUid? disk)
    {
        if (disk is not { } payload || raid.NuclearDisk != payload || !TryComp(bomb, out NukeComponent? nuke)
            || nuke.Status == NukeStatus.ARMED || !_interaction.InRangeUnobstructed(npc.Owner, bomb)
            || !_blocker.CanInteract(npc.Owner, bomb))
            return;

        var xform = Transform(bomb);
        if (!IsDiskInBomb(bomb, payload))
        {
            if (!_hands.TrySelect(npc, payload)
                && (!TryGetRaidItemAccess(payload, out var owner, out var carriedItem, out _) || owner != npc.Owner
                    || !PrepareRaidLootHand(npc, carriedItem) || !TryPrepareHand(npc, payload)))
                return;

            if (_slots.TryGetSlot(bomb, SharedNukeComponent.NukeDiskSlotId, out var slot))
                _slots.TryInsertFromHand(bomb, slot, npc);
            return;
        }

        var onSite = xform.GridUid == raid.StationGrid && CanPlant(xform.Coordinates, nuke);
        if (!onSite)
        {
            if (xform.Anchored)
                RaiseLocalEvent(bomb, new NukeAnchorMessage { Actor = npc });
            else if (!_pulling.IsPulled(bomb))
                _pulling.TryStartPull(npc, bomb);
            return;
        }

        CancelPull(npc);
        if (!xform.Anchored)
        {
            RaiseLocalEvent(bomb, new NukeAnchorMessage { Actor = npc });
            return;
        }

        if (nuke.Status == NukeStatus.AWAIT_CODE && raid.BombCode is { } code)
        {
            RaiseLocalEvent(bomb, new NukeKeypadClearMessage { Actor = npc });
            foreach (var digit in code)
                RaiseLocalEvent(bomb, new NukeKeypadMessage(digit - '0') { Actor = npc });
            RaiseLocalEvent(bomb, new NukeKeypadEnterMessage { Actor = npc });
            return;
        }

        if (nuke.Status == NukeStatus.AWAIT_ARM)
        {
            RaiseLocalEvent(bomb, new NukeArmedMessage { Actor = npc });
            if (nuke.Status == NukeStatus.ARMED)
            {
                raid.ArmedAt = _time.CurTime;
                BeginExtraction(raid, _time.CurTime);
            }
        }
    }

    private void CheckObjective(Entity<AutonomousRaidComponent> raid, TimeSpan now)
    {
        if (raid.Comp.Mission.Kind == RaidMission.Bloodline)
        {
            CheckBloodlineObjective(raid, now);
            return;
        }

        if (raid.Comp.Mission.Kind == RaidMission.Assault)
        {
            CheckAssaultObjective(raid, now);
            return;
        }

        if (raid.Comp.Mission.Kind == RaidMission.Nuclear)
        {
            UpdateNuclearKnowledge(raid.Comp, now);
            if (TryComp(raid.Comp.Bomb, out NukeComponent? nuke)
                && nuke.Status == NukeStatus.ARMED && Transform(raid.Comp.Bomb!.Value).GridUid == raid.Comp.StationGrid)
            {
                raid.Comp.ArmedAt ??= now;
                BeginExtraction(raid.Comp, now);
            }

            return;
        }

        if (raid.Comp.Payload is { } payload)
        {
            if (TerminatingOrDeleted(payload))
                raid.Comp.Payload = null;
            else if (raid.Comp.MissionActor is not { } actor || !IsPersonalItem(actor, payload))
            {
                if (raid.Comp.Bomb is not { } bomb || !IsDiskInBomb(bomb, payload))
                    raid.Comp.Payload = null;
            }
        }

        if (raid.Comp.Mission.Kind == RaidMission.Sabotage && raid.Comp.SabotagedCount >= raid.Comp.Mission.SabotageCount)
        {
            raid.Comp.ObjectiveAchieved = true;
            BeginExtraction(raid.Comp, now);
        }
    }

    private void OnNukeExploded(NukeExplodedEvent args)
    {
        var query = EntityQueryEnumerator<AutonomousRaidComponent>();
        while (query.MoveNext(out var uid, out var raid))
        {
            if (raid.Mission.Kind != RaidMission.Nuclear || !TryComp(raid.Bomb, out NukeComponent? nuke)
                || !nuke.Exploded || args.OwningStation != raid.StationGrid)
                continue;

            raid.NuclearDetonated = true;
            if (!CompleteNuclearMission((uid, raid)) && raid.Phase == RaidPhase.Active)
                BeginExtraction(raid, _time.CurTime);
            return;
        }
    }

    private bool CompleteNuclearMission(Entity<AutonomousRaidComponent> raid)
    {
        if (raid.Comp.Phase == RaidPhase.Finished || !raid.Comp.NuclearDetonated || !raid.Comp.ArrivedHome)
            return false;

        raid.Comp.ObjectiveAchieved = true;
        FinishRaid(raid);
        if (_ticker.RunLevel == GameRunLevel.InRound)
            _roundEnd.EndRound();
        return true;
    }

    private void OnRoundEndText(RoundEndTextAppendEvent args)
    {
        var query = EntityQueryEnumerator<AutonomousRaidComponent>();
        while (query.MoveNext(out _, out var raid))
        {
            args.AddLine(Loc.GetString(raid.ObjectiveAchieved ? "autonomous-raid-report-success" : "autonomous-raid-report-failure",
                ("casualties", raid.Casualties)));
        }
    }
}
