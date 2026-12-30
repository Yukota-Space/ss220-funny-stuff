// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Physics;
using Content.Shared.SS220.AutonomousRaid;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using System.Numerics;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private static readonly Vector2i[] SearchDirections =
        [new(1, 0), new(1, 1), new(0, 1), new(-1, 1), new(-1, 0), new(-1, -1), new(0, -1), new(1, -1)];

    private readonly record struct SquadContact(EntityUid Member, EntityCoordinates Position,
        EntityCoordinates? SearchGoal, RaidIntent Intent, EntityUid? Subject, bool Busy);
    private readonly List<SquadContact> _squadContacts = new(20);
    private EntityUid _squadObserver;
    private TimeSpan _squadObservationTime;

    private void ReadSquadContacts(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TimeSpan now)
    {
        if (_squadObserver == npc.Owner && _squadObservationTime == now)
            return;

        _squadContacts.Clear();
        _squadObserver = npc.Owner;
        _squadObservationTime = now;
        foreach (var member in raid.Members)
        {
            if (member == npc.Owner || !npc.Comp.Observations.TryGetValue(member, out var seen)
                || now - seen.SeenAt > TimeSpan.FromSeconds(3) || !IsOperative(member)
                || !TryComp(member, out AutonomousRaiderComponent? ally))
                continue;

            var busy = ally.FailedMoves < 2 && now <= ally.NextDecision + TimeSpan.FromSeconds(1)
                && !(ally.FailedTarget is { } failed && ally.Target == failed && now < ally.RetryTargetAfter);
            var subject = ally.Intent == RaidIntent.Loot ? ally.Tool ?? ally.Target : ally.Target;
            var goal = !busy ? null : ally.Intent switch
            {
                RaidIntent.Move => ally.Destination,
                RaidIntent.Fight => ally.ContactSearchPoint,
                _ => null
            };
            _squadContacts.Add(new SquadContact(member, seen.Position, goal, ally.Intent, subject, busy));
        }
    }

    private void ConsiderSquadTask(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TimeSpan now,
        ref RaidOrder order, RaidOrder candidate)
    {
        var subject = candidate.Intent == RaidIntent.Loot ? candidate.Tool ?? candidate.Target : candidate.Target;
        if (subject == null)
            return;

        var continuing = npc.Comp.Intent == candidate.Intent && npc.Comp.Target == candidate.Target
            && npc.Comp.Tool == candidate.Tool && npc.Comp.FailedMoves < 2;
        var score = candidate.Score + (continuing ? 3f : 0f);
        if (score <= order.Score)
            return;

        ReadSquadContacts(npc, raid, now);
        foreach (var ally in _squadContacts)
        {
            if (!ally.Busy || ally.Intent != candidate.Intent || ally.Subject != subject)
                continue;
            if (continuing && npc.Owner.Id < ally.Member.Id)
                continue;
            if (npc.Comp.NeedsAir && candidate.Intent == RaidIntent.Loot)
                score -= 8f;
            else
                return;

            break;
        }

        Consider(ref order, candidate with { Score = score });
    }

    private static int SearchSlot(EntityUid member, AutonomousRaidComponent raid)
    {
        var seat = raid.Members.IndexOf(member);
        return (Math.Max(seat, 0) * 3) & 7;
    }

    private static Vector2i SampleSearchOffset(int sample, int slot)
    {
        var direction = SearchDirections[(slot + sample) & 7];
        var diagonal = direction.X != 0 && direction.Y != 0;
        var radius = (sample / SearchDirections.Length) switch
        {
            0 => 3,
            1 => diagonal ? 5 : 7,
            2 => 2,
            _ => 1,
        };
        return direction * radius;
    }

    private float ScoreSearchSpace(EntityCoordinates point, Vector2 delta, int slot)
    {
        var heading = SearchDirections[slot];
        var preferred = Vector2.Normalize(new Vector2(heading.X, heading.Y));
        var alignment = delta.LengthSquared() > .001f ? Vector2.Dot(Vector2.Normalize(delta), preferred) : 0f;
        var crowding = 0f;
        foreach (var ally in _squadContacts)
        {
            if (ally.Position.EntityId == point.EntityId)
                crowding = MathF.Max(crowding, 2.5f - Vector2.Distance(point.Position, ally.Position.Position));
            if (ally.SearchGoal is { } goal && goal.EntityId == point.EntityId)
                crowding = MathF.Max(crowding, 5f - Vector2.Distance(point.Position, goal.Position));
        }
        return alignment * 1.7f - crowding * 1.8f;
    }

    private bool TryGetSquadRallyPoint(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, EntityUid gridUid, MapGridComponent grid, int slot, TimeSpan now, out RaidOrder order)
    {
        order = default;
        if (raid.Leader is not { } leader || npc.Owner == leader || !IsOperative(leader)
            || npc.Comp.Role is not (RaidRole.Medic or RaidRole.Operative or RaidRole.Pilot)
            || npc.Comp.FailedTarget == leader && now < npc.Comp.RetryTargetAfter
            || !npc.Comp.Observations.TryGetValue(leader, out var known)
            || now - known.SeenAt > TimeSpan.FromSeconds(5) || known.Position.EntityId != gridUid
            || !xform.Coordinates.TryDistance(EntityManager, known.Position, out var distance))
            return false;

        var following = npc.Comp.Intent == RaidIntent.Move && npc.Comp.Target == leader;
        if (distance <= (following ? 4.5f : 7f))
            return false;

        var origin = _map.TileIndicesFor(gridUid, grid, known.Position);
        if (following && npc.Comp.Destination is { } current && current.EntityId == gridUid
            && Vector2.DistanceSquared(current.Position, known.Position.Position) < 20.25f
            && xform.Coordinates.TryDistance(EntityManager, current, out var left) && left > .95f
            && CanStandAt(current, _map.TileIndicesFor(gridUid, grid, current)))
        {
            order = new RaidOrder(RaidIntent.Move, 33, current, leader);
            return true;
        }

        var best = float.NegativeInfinity;
        for (var i = 0; i < SearchDirections.Length; i++)
        {
            var heading = SearchDirections[(slot + i) & 7];
            var index = origin + heading * 2;
            var point = _map.GridTileToLocal(gridUid, grid, index);
            if (!CanStandAt(point, index))
                continue;

            var score = ScoreSearchSpace(point, point.Position - known.Position.Position, slot);
            if (score <= best)
                continue;

            best = score;
            order = new RaidOrder(RaidIntent.Move, 33, point, leader);
        }

        return float.IsFinite(best);

        bool CanStandAt(EntityCoordinates point, Vector2i index)
        {
            return !IsRaidWaypointBlocked(npc.Comp, point)
                && _map.TryGetTileRef(gridUid, grid, index, out var tile) && IsOpenRaidFloor(tile)
                && !IsHazardousAir(point) && _interaction.InRangeUnobstructed(npc, point, SightRange, CollisionGroup.Opaque);
        }
    }

    private const int LootMemoryCapacity = 36;
    private const int SearchSectorCapacity = 256;
    private static readonly TimeSpan LootMemoryDuration = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan SectorMemoryDuration = TimeSpan.FromSeconds(110);
    private readonly List<EntityUid> _expiredRaidObservations = new(MemoryCapacity);

    private void ExpireRaidObservations(AutonomousRaiderComponent npc, AutonomousRaidComponent raid, TimeSpan now)
    {
        _expiredRaidObservations.Clear();
        foreach (var (uid, observation) in npc.Observations)
        {
            var age = now - observation.SeenAt;
            if (age <= LootMemoryDuration || uid == npc.Target || uid == npc.Hostile)
                continue;

            if (age > MemoryDuration || TerminatingOrDeleted(uid)
                || npc.KnownItems.Contains(uid) && !IsObjectiveEntity(raid, uid))
                _expiredRaidObservations.Add(uid);
        }

        foreach (var entry in _expiredRaidObservations)
        {
            npc.Observations.Remove(entry);
            npc.KnownItems.Remove(entry);
        }
    }

    private EntityUid? PickObservedThreat(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, float range, TimeSpan now)
    {
        ReadSquadContacts(npc, raid, now);
        EntityUid? best = null;
        var bestScore = float.NegativeInfinity;

        foreach (var threat in npc.Comp.VisibleHostiles)
        {
            if (TerminatingOrDeleted(threat) || !TryComp(threat, out TransformComponent? threatTransform)
                || !xform.Coordinates.TryDistance(EntityManager, threatTransform.Coordinates, out var distance))
                continue;

            var supportRole = npc.Comp.Role is RaidRole.Assault or RaidRole.Commander or RaidRole.Operative;
            var medicalPressure = 0f;
            var engaged = 0;
            foreach (var ally in _squadContacts)
            {
                if (!ally.Busy)
                    continue;

                if (ally.Intent == RaidIntent.Fight && ally.Subject == threat)
                    engaged++;
                if (supportRole && ally.Intent is (RaidIntent.Treat or RaidIntent.Rescue)
                    && ally.Position.TryDistance(EntityManager, threatTransform.Coordinates, out var careDistance)
                    && careDistance < 4.25f
                    && _interaction.InRangeUnobstructed(_transform.ToMapCoordinates(ally.Position), threat, 4.25f, ClearFireMask))
                    medicalPressure = MathF.Max(medicalPressure, (4.25f - careDistance) * 1.65f);
            }

            var score = range - distance + (IsNuclearDiskDefender(raid, threat) ? 18f : 0f)
                + (npc.Comp.Hostile == threat ? 2f : 0f)
                + (npc.Comp.LastAggressor == threat && now < npc.Comp.ThreatUntil ? 4f : 0f)
                - Math.Min(engaged, 3) * .85f + medicalPressure;
            if (score <= bestScore)
                continue;

            best = threat;
            bestScore = score;
        }

        return best;
    }

    private static (EntityUid Grid, int X, int Y) SearchSector(EntityCoordinates point)
    {
        return (point.EntityId, (int) MathF.Floor(point.Position.X / 4f), (int) MathF.Floor(point.Position.Y / 4f));
    }

    private void RememberSearchSector(AutonomousRaidComponent raid, TransformComponent xform, TimeSpan now)
    {
        if (xform.GridUid is not { } grid || !TryComp(grid, out MapGridComponent? component))
            return;

        var index = _map.TileIndicesFor(grid, component, xform.Coordinates);
        var local = _map.GridTileToLocal(grid, component, index);
        var sector = SearchSector(local);
        if (!raid.SearchCoverage.ContainsKey(sector) && raid.SearchCoverage.Count >= SearchSectorCapacity)
        {
            var oldest = now;
            var discard = sector;
            foreach (var (key, visitedAt) in raid.SearchCoverage)
            {
                if (visitedAt > oldest)
                    continue;

                oldest = visitedAt;
                discard = key;
            }

            raid.SearchCoverage.Remove(discard);
        }

        raid.SearchCoverage[sector] = now;
    }

    private static float ScoreSearchCoverage(AutonomousRaidComponent raid, EntityCoordinates point, TimeSpan now)
    {
        if (!raid.SearchCoverage.TryGetValue(SearchSector(point), out var visitedAt))
            return 5f;

        var age = now - visitedAt;
        if (age >= SectorMemoryDuration)
            return 2f;

        return -6f * (1f - (float) (age.TotalSeconds / SectorMemoryDuration.TotalSeconds));
    }
}
