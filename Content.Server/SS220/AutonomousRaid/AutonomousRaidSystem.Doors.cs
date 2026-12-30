// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Server.NPC.Components;
using Content.Shared.DoAfter;
using Content.Shared.Doors.Components;
using Content.Shared.Emag.Components;
using Content.Shared.Emag.Systems;
using Content.Shared.Prying.Components;
using Content.Shared.Prying.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.SS220.AutonomousRaid;

[ByRefEvent]
public record struct RaidDoorObstacleEvent(EntityUid Door, DoorComponent Component, bool Handled = false, bool Passable = false);

public sealed partial class AutonomousRaidSystem
{
    [Dependency] private PryingSystem _raidPrying = default!;
    [Dependency] private SharedDoAfterSystem _raidDoorActions = default!;
    [Dependency] private EmagSystem _raidEmag = default!;

    private const float NormalDoorCost = .5f;
    private const float ToolDoorCost = 8f;
    private const float BreakDoorCost = 45f;
    private static readonly TimeSpan DoorWorkTimeout = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan DoorMemory = TimeSpan.FromSeconds(45);

    private bool TryFindPryingTool(Entity<AutonomousRaiderComponent> npc, EntityUid target, out EntityUid tool)
    {
        foreach (var item in npc.Comp.Inventory)
        {
            if (!IsPersonalItem(npc, item) || !TryComp(item, out PryingComponent? prying) || !prying.Enabled)
                continue;

            var attempt = new BeforePryEvent(npc.Owner, prying.PryPowered, prying.Force, true);
            RaiseLocalEvent(target, ref attempt);
            if (attempt.Cancelled)
                continue;

            tool = item;
            return true;
        }

        tool = default;
        return false;
    }

    private bool IsUsableEmag(Entity<AutonomousRaiderComponent> npc, EntityUid target, EntityUid item)
    {
        return IsPersonalItem(npc, item) && _raidEmag.CanApplyEmagType(item, target, EmagType.Access)
            && TryComp(target, out AirlockComponent? airlock) && airlock.Powered;
    }

    private float GetRaidDoorCost(Entity<AutonomousRaiderComponent> npc, EntityUid uid, DoorComponent door, TimeSpan now)
    {
        if (door.State is DoorState.Open or DoorState.Opening or DoorState.Emagging)
            return NormalDoorCost;

        if (npc.Comp.DoorCooldowns.TryGetValue(uid, out var retry) && now < retry
            || TryComp(uid, out FirelockComponent? firelock) && firelock.IsLocked)
            return 0f;

        if (door.State != DoorState.Welded)
        {
            if (_doors.CanOpen(uid, door, npc.Owner))
                return NormalDoorCost;

            if ((firelock == null || firelock.Powered)
                && (!TryComp(uid, out DoorBoltComponent? bolts) || !bolts.BoltsDown)
                && CanPresentRaidAccessCard(npc, uid))
                return NormalDoorCost + 1f;

            if (door.CanPry && TryFindPryingTool(npc, uid, out _))
                return ToolDoorCost;

            foreach (var item in npc.Comp.Inventory)
            {
                if (IsUsableEmag(npc, uid, item))
                    return ToolDoorCost;
            }
        }

        return CanBreakRouteDoor(npc, uid) ? BreakDoorCost : 0f;
    }

    private void SurveyRaidDoors(Entity<AutonomousRaiderComponent> npc, TimeSpan now)
    {
        var state = npc.Comp;
        if (now < state.NextDoorSurvey)
            return;
        state.NextDoorSurvey = now + TimeSpan.FromSeconds(1.5);

        var expired = new List<EntityUid>();
        foreach (var (uid, observation) in state.KnownDoors)
        {
            if (now >= observation.Expires || TerminatingOrDeleted(uid))
                expired.Add(uid);
        }

        foreach (var uid in expired)
        {
            state.KnownDoors.Remove(uid);
            state.DoorAttempts.Remove(uid);
            state.DoorCooldowns.Remove(uid);
        }

        foreach (var uid in state.Nearby)
        {
            if (!TryComp(uid, out DoorComponent? door) || !TryComp(uid, out TransformComponent? xform)
                || xform.GridUid == null || !CanSee(npc, uid, 9f))
                continue;

            if (door.State == DoorState.Open)
            {
                state.DoorCooldowns.Remove(uid);
                state.DoorAttempts.Remove(uid);
            }

            state.KnownDoors[uid] = (xform.Coordinates, GetRaidDoorCost(npc, uid, door, now), now + DoorMemory);
        }

        PublishRaidDoorCosts(npc);
    }

    private static float CombineDoorCosts(float first, float next)
    {
        return first <= 0f || next <= 0f ? 0f : Math.Max(first, next);
    }

    private void PublishRaidDoorCosts(Entity<AutonomousRaiderComponent> npc)
    {
        var state = npc.Comp;
        var costs = new Dictionary<(EntityUid Grid, Vector2i Tile), float>();
        foreach (var (_, observation) in state.KnownDoors)
        {
            var gridUid = _transform.GetGrid(observation.Position);
            if (gridUid is not { } uid || !TryComp(uid, out MapGridComponent? grid))
                continue;

            var key = (uid, _map.TileIndicesFor(uid, grid, observation.Position));
            costs[key] = costs.TryGetValue(key, out var prior)
                ? CombineDoorCosts(prior, observation.Cost)
                : observation.Cost;
        }

        state.RaidDoorCosts = costs;
        if (!TryComp(npc, out NPCSteeringComponent? steering))
            return;

        steering.RaidDoorCosts = costs;
        if (_raidDoorActions.IsRunning(steering.DoAfterId) || TryComp(npc, out DoAfterComponent? doing) && doing.DoAfters.Count > 0)
            return;

        foreach (var node in steering.CurrentPath)
        {
            if ((node.Data.Flags & Content.Shared.NPC.PathfindingBreadcrumbFlag.Door) == 0 || !costs.TryGetValue((node.GraphUid, new Vector2i((int) Math.Floor(node.Box.Center.X),
                    (int) Math.Floor(node.Box.Center.Y))), out var cost) || cost > 0f)
                continue;

            steering.Status = SteeringStatus.NoPath;
            return;
        }
    }

    private void RememberRefusedDoor(Entity<AutonomousRaiderComponent> npc, EntityUid uid)
    {
        var now = _time.CurTime;
        npc.Comp.DoorCooldowns[uid] = now + TimeSpan.FromSeconds(15);
        npc.Comp.KnownDoors[uid] = (Transform(uid).Coordinates, 0f, now + DoorMemory);
        npc.Comp.ExploreUntil = now;
        npc.Comp.NextDecision = now;
        PublishRaidDoorCosts(npc);
    }

    private void OnRaidDoorObstacle(EntityUid uid, AutonomousRaiderComponent component, ref RaidDoorObstacleEvent args)
    {
        args.Handled = true;
        args.Passable = OperateDoor((uid, component), args.Door, args.Component);
    }

    private EntityUid? GetClosedPassageLayer(EntityUid passage)
    {
        var xform = Transform(passage);
        if (xform.GridUid is not { } gridUid || !TryComp(gridUid, out MapGridComponent? grid))
            return null;

        var index = _map.TileIndicesFor(gridUid, grid, xform.Coordinates);
        EntityUid? selected = null;
        var best = int.MaxValue;
        foreach (var entity in _map.GetAnchoredEntities(gridUid, grid, index))
        {
            if (!TryComp(entity, out DoorComponent? door) || door.State == DoorState.Open
                || EntityManager.IsQueuedForDeletion(entity))
                continue;

            var priority = HasComp<FirelockComponent>(entity) ? 0 : 1;
            if (priority < best || priority == best && selected is { } other && entity.Id < other.Id)
            {
                best = priority;
                selected = entity;
            }
        }

        return selected;
    }

    private bool CanBreakRouteDoor(Entity<AutonomousRaiderComponent> npc, EntityUid door)
    {
        if (!TryComp(npc.Comp.Raid, out AutonomousRaidComponent? raid) || raid.Phase != RaidPhase.Active
            || raid.Mission.Kind == RaidMission.Bloodline && !BloodlineMayAct(raid, _time.CurTime)
            || !IsOnAssaultStation(raid, door) || !IsBreakableRaidStructure(door))
            return false;

        foreach (var item in npc.Comp.Inventory)
        {
            if (IsRaidStructureTool(item) && IsPersonalItem(npc, item))
                return true;
        }

        return false;
    }

    private bool AnotherRaiderIsOpening(Entity<AutonomousRaiderComponent> npc, EntityUid door, TimeSpan now)
    {
        if (!TryComp(npc.Comp.Raid, out AutonomousRaidComponent? raid))
            return false;

        foreach (var uid in raid.Members)
        {
            if (uid == npc.Owner || !TryComp(uid, out AutonomousRaiderComponent? ally))
                continue;

            if (ally.DoorPryTarget == door && _raidDoorActions.IsRunning(ally.DoorPryAction)
                || ally.DoorBreakTarget == door && now < ally.DoorBreakTouch + TimeSpan.FromSeconds(1.6))
                return true;
        }

        return false;
    }

    private bool TryBreakRouteDoor(Entity<AutonomousRaiderComponent> npc, EntityUid uid, TimeSpan now)
    {
        var state = npc.Comp;
        if (!CanBreakRouteDoor(npc, uid) || !_blocker.CanAttack(npc))
            return false;

        var damage = Damage(uid);
        if (state.DoorBreakTarget != uid || now > state.DoorBreakTouch + DoorWorkTimeout)
        {
            state.DoorBreakTarget = uid;
            state.DoorBreakDamage = damage;
            state.DoorBreakProgress = now;
            state.DoorBreakDeadline = now + TimeSpan.FromSeconds(70);
        }

        state.DoorBreakTouch = now;
        if (damage > state.DoorBreakDamage)
        {
            state.DoorBreakProgress = now;
            state.DoorBreakDamage = damage;
        }

        if (now >= state.DoorBreakDeadline || now >= state.DoorBreakProgress + DoorWorkTimeout)
        {
            state.DoorBreakTarget = null;
            return false;
        }

        if (!TryGetStructureWeapon(npc, out var weapon, out var melee)
            || !_interaction.InRangeUnobstructed(npc.Owner, uid, melee.Range))
        {
            state.DoorBreakTarget = null;
            return false;
        }

        state.NextAction = now + TimeSpan.FromSeconds(.45);
        if (now >= melee.NextAttack)
        {
            if (TryComp(state.Raid, out AutonomousRaidComponent? raid) && raid.Mission.Kind == RaidMission.Bloodline)
                TrackBloodlineTarget((state.Raid, raid), uid);

            _melee.AttemptLightAttack(npc, weapon, melee, uid);
        }

        return true;
    }

    private bool OperateDoor(Entity<AutonomousRaiderComponent> npc, EntityUid uid, DoorComponent door)
    {
        var state = npc.Comp;
        var now = _time.CurTime;
        if (GetClosedPassageLayer(uid) is { } layer && layer != uid && TryComp(layer, out DoorComponent? outer))
        {
            uid = layer;
            door = outer;
        }

        if (door.State is DoorState.Open or DoorState.Opening or DoorState.Emagging or DoorState.Closing)
            return true;

        if (!_interaction.InRangeUnobstructed(npc.Owner, uid))
            return false;

        if (GetRaidDoorCost(npc, uid, door, now) <= 0f)
        {
            if (!state.DoorCooldowns.TryGetValue(uid, out var until) || now >= until)
                RememberRefusedDoor(npc, uid);
            return false;
        }

        if (!CanStartAction(npc) || now < state.NextAction || AnotherRaiderIsOpening(npc, uid, now))
            return true;

        if (state.DoorBreakTarget == uid && now < state.DoorBreakTouch + DoorWorkTimeout)
        {
            if (TryBreakRouteDoor(npc, uid, now))
                return true;

            RememberRefusedDoor(npc, uid);
            return false;
        }

        if (!state.DoorAttempts.TryGetValue(uid, out var attempt) || now >= attempt.Expires)
            attempt = (0, now + TimeSpan.FromSeconds(10));

        if (attempt.Count >= 2)
        {
            if (TryBreakRouteDoor(npc, uid, now))
                return true;

            RememberRefusedDoor(npc, uid);
            return false;
        }

        if (door.State == DoorState.Welded)
        {
            if (TryBreakRouteDoor(npc, uid, now))
                return true;

            RememberRefusedDoor(npc, uid);
            return false;
        }

        state.DoorAttempts[uid] = (attempt.Count + 1, attempt.Expires);
        state.NextAction = now + TimeSpan.FromSeconds(1.8);
        if (_doors.TryOpen(uid, door, npc.Owner, quiet: true))
            return true;

        if (TryPresentRaidAccessCard(npc, uid) && _doors.TryOpen(uid, door, npc.Owner, quiet: true))
            return true;

        if (door.CanPry && TryFindPryingTool(npc, uid, out var pry) && TryPrepareHand(npc, pry)
            && _raidPrying.TryPry(uid, npc.Owner, out var id, pry) && id != null)
        {
            state.DoorPryTarget = uid;
            state.DoorPryAction = id;
            if (TryComp(npc, out NPCSteeringComponent? steering))
                steering.DoAfterId = id;
            return true;
        }

        foreach (var item in state.Inventory)
        {
            if (IsUsableEmag(npc, uid, item) && TryPrepareHand(npc, item)
                && _raidEmag.TryEmagEffect(item, npc.Owner, uid))
                return true;
        }

        if (TryBreakRouteDoor(npc, uid, now))
            return true;

        RememberRefusedDoor(npc, uid);
        return false;
    }
}
