// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Shared.SS220.AutonomousRaid;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private static readonly TimeSpan ContactMemory = TimeSpan.FromSeconds(7);

    private EntityCoordinates ContactPosition(TransformComponent xform)
    {
        return xform.GridUid is { } grid ? _transform.WithEntityId(xform.Coordinates, grid)
            : xform.MapUid is { } map ? _transform.WithEntityId(xform.Coordinates, map)
            : xform.Coordinates;
    }

    private static void RememberVisibleContact(AutonomousRaiderComponent state, EntityUid target, EntityCoordinates position, TimeSpan now)
    {
        if (state.Hostile != target || now - state.LastHostileAt > ContactMemory)
            state.ContactHeading = Vector2.Zero;
        else if (state.LastHostilePosition is { } previous && position.EntityId == previous.EntityId)
        {
            var displacement = position.Position - previous.Position;
            if (displacement.LengthSquared() >= .0625f)
                state.ContactHeading = Vector2.Normalize(displacement);
        }
        else
            state.ContactHeading = Vector2.Zero;

        state.Hostile = target;
        state.LastHostilePosition = position;
        state.LastHostileAt = now;
        state.ContactSearchPoint = null;
        state.ContactSearchChecks = 0;
    }

    private static void ForgetHostileContact(AutonomousRaiderComponent state)
    {
        state.Hostile = null;
        state.LastHostilePosition = null;
        state.ContactHeading = Vector2.Zero;
        state.ContactSearchPoint = null;
        state.ContactSearchChecks = 0;
    }

    private void RunContactSweep(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, EntityUid target, TimeSpan now)
    {
        var state = npc.Comp;
        if (state.Hostile == target && state.LastHostilePosition is { } lastSeen && now - state.LastHostileAt < ContactMemory)
        {
            if (state.ContactSearchChecks == 0 && !IsRaidWaypointBlocked(state, lastSeen)
                && !TryMoveTo(npc, raid, lastSeen, .8f))
                return;

            if (state.ContactSearchPoint is { } current && !IsRaidWaypointBlocked(state, current)
                && !TryMoveTo(npc, raid, current, .42f))
                return;

            if (state.ContactSearchChecks < 2 && state.Role is not (RaidRole.Medic or RaidRole.Pilot)
                && PickContactSearchPoint(npc, raid, xform, lastSeen, now) is { } next)
            {
                state.ContactSearchChecks++;
                state.ContactSearchPoint = next;
                state.Destination = next;
                TryMoveTo(npc, raid, next, .42f);
                return;
            }
        }

        ForgetHostileContact(state);
        StopMoving(npc);
        state.NextDecision = now;
    }

    private EntityCoordinates? PickContactSearchPoint(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, EntityCoordinates lastSeen, TimeSpan now)
    {
        if (xform.GridUid is not { } gridUid || lastSeen.EntityId != gridUid || !TryComp(gridUid, out MapGridComponent? grid))
            return null;

        var start = _transform.WithEntityId(xform.Coordinates, gridUid).Position;
        var origin = _map.TileIndicesFor(gridUid, grid, lastSeen);
        var slot = SearchSlot(npc.Owner, raid);
        var best = float.NegativeInfinity;
        EntityCoordinates? selected = null;
        ReadSquadContacts(npc, raid, now);
        for (var i = 0; i < SearchDirections.Length * 2; i++)
        {
            var offset = SearchDirections[(slot + i) % SearchDirections.Length] * (1 + i / SearchDirections.Length);
            var point = _map.GridTileToLocal(gridUid, grid, origin + offset);
            var distance = Vector2.Distance(start, point.Position);
            if (distance is < .85f or > 4.25f || IsRaidWaypointBlocked(npc.Comp, point)
                || npc.Comp.ContactSearchPoint is { } previous && SameRoutePoint(previous, point, 1.05f))
                continue;

            var delta = point.Position - lastSeen.Position;
            var heading = Vector2.Dot(Vector2.Normalize(delta), npc.Comp.ContactHeading);
            var score = ScoreSearchSpace(point, delta, slot) + heading * 2f - distance * .25f;
            if (npc.Comp.Visited.TryGetValue(point, out var visited) && now - visited < ContactMemory)
                score -= 3f;

            // Prefer a nearby opening reachable from here over a speculative route behind a wall.
            if (score <= best || !CasualtyFloorSafe(point)
                || !_interaction.InRangeUnobstructed(npc, point, 4.3f, ClearFireMask))
                continue;

            best = score;
            selected = point;
        }

        return selected;
    }
}
