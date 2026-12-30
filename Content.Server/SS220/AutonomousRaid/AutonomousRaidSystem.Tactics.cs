// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Shared.Mobs.Components;
using Content.Shared.Physics;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics;
using Robust.Shared.Player;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private readonly HashSet<Entity<AutonomousRaiderComponent>> _shotListeners = new();
    private TimeSpan _nextGunshotSurvey;
    private readonly HashSet<Entity<MobStateComponent>> _fireLaneMobs = new();
    private const float ShotHearingRange = 13f;
    private const CollisionGroup ClearFireMask = CollisionGroup.Impassable | CollisionGroup.InteractImpassable;

    private void OnRaidGunshot(Entity<GunComponent> gun, ref GunShotEvent args)
    {
        var now = _time.CurTime;
        if (now < _nextGunshotSurvey || args.Ammo.Count == 0 || !TryComp(args.User, out TransformComponent? source)
            || source.GridUid is not { } grid || !TryComp(grid, out MapGridComponent? mapGrid)
            || _atmosphere.GetTileMixture((args.User, source)) is not { Pressure: > 9f })
            return;

        _nextGunshotSurvey = now + TimeSpan.FromSeconds(0.10);
        var origin = _transform.ToMapCoordinates(source.Coordinates);
        var emitterTile = _map.TileIndicesFor(grid, mapGrid, source.Coordinates);
        _shotListeners.Clear();
        _lookup.GetEntitiesInRange(origin, ShotHearingRange, _shotListeners, LookupFlags.Dynamic);
        foreach (var listener in _shotListeners)
        {
            if (listener.Owner == args.User || listener.Comp.Hostile != null || listener.Comp.Surrendered ||
                now < listener.Comp.NextHearingCheck || !listener.Comp.HasBoarded ||
                !TryComp(listener.Comp.Raid, out AutonomousRaidComponent? raid) || raid.Phase != RaidPhase.Active ||
                raid.Members.Contains(args.User) || _factions.IsEntityFriendly(listener.Owner, args.User) ||
                !_mobState.IsAlive(listener) || HasComp<ActorComponent>(listener) ||
                !TryComp(listener, out TransformComponent? xform) || xform.GridUid != grid)
                continue;

            var ear = _transform.GetWorldPosition(xform);
            var position = origin.Position - ear;
            var distance = position.Length();
            if (distance < 0.3f || distance > ShotHearingRange)
                continue;

            var ray = new CollisionRay(ear, position / distance, (int) ClearFireMask);
            var wall = _raidNavigationPhysics.IntersectRayPenetration(origin.MapId, ray, distance - 0.1f, args.User);
            if (distance + wall * 3.8f > ShotHearingRange)
                continue;

            // Through partitions the sound identifies a sector. It conveys no actor identity.
            var spread = wall > 0.22f ? 2 : 1;
            var estimate = emitterTile + new Vector2i(_random.Next(-spread, spread + 1), _random.Next(-spread, spread + 1));
            if (!_map.TryGetTileRef(grid, mapGrid, estimate, out var tile) || !IsOpenRaidFloor(tile))
                estimate = emitterTile;

            listener.Comp.HeardGunshot = _map.GridTileToLocal(grid, mapGrid, estimate);
            listener.Comp.HeardGunshotUntil = now + TimeSpan.FromSeconds(6.5);
            listener.Comp.NextHearingCheck = now + TimeSpan.FromSeconds(1.05);
            listener.Comp.NextDecision = now;
            listener.Comp.Stress = MathF.Min(1f, listener.Comp.Stress + 0.035f * (1f - listener.Comp.Composure));
        }
    }

    private void ScoreHeardGunshot(Entity<AutonomousRaiderComponent> npc, TransformComponent xform, TimeSpan now,
        ref RaidOrder order)
    {
        if (npc.Comp.Role is not (RaidRole.Scout or RaidRole.Assault) || npc.Comp.Hostile != null ||
            npc.Comp.NeedsTreatment || npc.Comp.NeedsAir || !npc.Comp.HasBoarded ||
            npc.Comp.HeardGunshot is not { } position || now >= npc.Comp.HeardGunshotUntil ||
            IsRaidWaypointBlocked(npc.Comp, position) ||
            !xform.Coordinates.TryDistance(EntityManager, position, out var distance))
            return;

        if (distance < 1.35f)
        {
            npc.Comp.HeardGunshot = null;
            return;
        }

        var curiosity = npc.Comp.Role == RaidRole.Scout ? 42f : 34f;
        Consider(ref order, new RaidOrder(RaidIntent.Move, curiosity + 10f * npc.Comp.Courage - distance * 0.46f, position));
    }

    private bool SafeLineOfFire(Entity<AutonomousRaiderComponent> npc, EntityUid? target, Vector2 shot, Vector2 origin,
        GunComponent? firearm = null)
    {
        var length = shot.Length();
        if (length < .03f)
            return false;

        var shooter = Transform(npc);
        var direction = shot / length;
        var normal = new Vector2(-direction.Y, direction.X);
        var spread = firearm == null ? 0f : MathF.Tan(Math.Clamp((float) firearm.MaxAngleModified.Theta * .5f + .035f, 0f, .8f));
        var range = length + (firearm == null ? .65f : 3.25f);
        var end = origin + direction * range;
        var area = new Box2(Vector2.Min(origin, end), Vector2.Max(origin, end)).Enlarged(1.25f + range * spread);
        var from = new MapCoordinates(origin, shooter.MapID);
        _fireLaneMobs.Clear();
        _lookup.GetEntitiesIntersecting(shooter.MapID, area, _fireLaneMobs, LookupFlags.Dynamic | LookupFlags.Static);
        foreach (var ally in _fireLaneMobs)
        {
            if (ally.Owner == npc.Owner || ally.Owner == target || _containers.IsEntityInContainer(ally)
                || !TryComp(ally, out PhysicsComponent? body) || !body.CanCollide
                || !TryComp(ally, out TransformComponent? xform)
                || !(HasComp<AutonomousRaiderComponent>(ally) || IsProtectedHostage(ally) || _factions.IsEntityFriendly(npc.Owner, ally.Owner)))
                continue;

            var position = _transform.GetWorldPosition(xform);
            var delta = position - origin;
            var projection = Vector2.Dot(delta, direction);
            if (projection < -.4f || projection > range + .4f)
                continue;

            var bounds = _raidNavigationPhysics.GetWorldAABB(ally, body: body, xform: xform);
            var radius = MathF.Max(.25f, (MathF.Abs(normal.X) * bounds.Width + MathF.Abs(normal.Y) * bounds.Height) * .5f);
            var width = radius + .14f + MathF.Max(0f, projection) * spread;
            var lateral = Vector2.Dot(delta, normal);
            if (firearm != null)
            {
                var flight = Math.Clamp(projection / MathF.Max(1f, firearm.ProjectileSpeedModified), 0f, .28f);
                var relativeVelocity = _raidNavigationPhysics.GetMapLinearVelocity(ally, body, xform)
                    - _raidNavigationPhysics.GetMapLinearVelocity(shooter.Coordinates);
                var futureLateral = lateral + Vector2.Dot(relativeVelocity, normal) * flight;
                if (MathF.Sign(futureLateral) != MathF.Sign(lateral))
                    lateral = 0f;
                else if (MathF.Abs(futureLateral) < MathF.Abs(lateral))
                    lateral = futureLateral;
            }

            // Ignore allies behind a solid partition while allowing for shots that pass the target.
            if (MathF.Abs(lateral) <= width
                && _interaction.InRangeUnobstructed(from, new MapCoordinates(position, shooter.MapID), range + .6f, ClearFireMask))
                return false;
        }

        return true;
    }

    private bool SeekFirePosition(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, EntityUid target, Vector2 targetPosition, GunComponent firearm, TimeSpan now)
    {
        if (npc.Comp.FirePositionTarget == target && npc.Comp.FirePosition is { } reserved && now < npc.Comp.FirePositionUntil)
        {
            var reservedOrigin = _transform.ToMapCoordinates(reserved).Position;
            if (SafeLineOfFire(npc, target, targetPosition - reservedOrigin, reservedOrigin, firearm)
                && !TryMoveTo(npc, raid, reserved, 0.43f))
                return true;

            npc.Comp.FirePosition = null;
        }

        if (now < npc.Comp.NextFirePositionSearch || xform.GridUid is not { } gridUid ||
            !TryComp(gridUid, out MapGridComponent? grid))
            return false;

        npc.Comp.NextFirePositionSearch = now + TimeSpan.FromSeconds(0.54);
        var center = _map.TileIndicesFor(gridUid, grid, xform.Coordinates);
        var start = _transform.GetWorldPosition(xform);
        var shot = targetPosition - start;
        if (shot.LengthSquared() < 0.001f)
            return false;

        var heading = Vector2.Normalize(shot);
        var score = float.NegativeInfinity;
        EntityCoordinates? selected = null;
        for (var i = 0; i < SearchDirections.Length * 2; i++)
        {
            var offset = SearchDirections[i % SearchDirections.Length] * (1 + i / SearchDirections.Length);
            var index = center + offset;
            if (!_map.TryGetTileRef(gridUid, grid, index, out var tile) || !IsOpenRaidFloor(tile) ||
                IsBlockedStandingTile(gridUid, grid, index))
                continue;

            var point = _map.GridTileToLocal(gridUid, grid, index);
            var mapPoint = _transform.ToMapCoordinates(point);
            var delta = targetPosition - mapPoint.Position;
            if (delta.LengthSquared() < 0.9f || IsRaidWaypointBlocked(npc.Comp, point) ||
                !_interaction.InRangeUnobstructed(npc, point, 3.6f, ClearFireMask) ||
                !_interaction.InRangeUnobstructed(target, point, SightRange, ClearFireMask) ||
                !SafeLineOfFire(npc, target, delta, mapPoint.Position, firearm) || IsHazardousAir(point))
                continue;

            var step = mapPoint.Position - start;
            var sideways = MathF.Abs(Vector2.Dot(step, new Vector2(-heading.Y, heading.X)));
            var candidate = sideways - step.Length() * 0.57f - MathF.Max(0f, Vector2.Dot(step, heading)) * 0.65f;
            if (candidate <= score)
                continue;

            selected = point;
            score = candidate;
        }

        if (selected is not { } firingPoint)
            return false;

        npc.Comp.FirePositionTarget = target;
        npc.Comp.FirePosition = firingPoint;
        npc.Comp.FirePositionUntil = now + TimeSpan.FromSeconds(2);
        return !TryMoveTo(npc, raid, firingPoint, 0.43f);
    }
}

