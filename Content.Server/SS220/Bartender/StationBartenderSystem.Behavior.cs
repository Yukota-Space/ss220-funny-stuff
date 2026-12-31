// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Server.NPC.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.Maps;
using Content.Shared.Mobs.Components;
using Content.Shared.Physics;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Random;

namespace Content.Server.SS220.Bartender;

public sealed partial class StationBartenderSystem
{
    [Dependency] private readonly TurfSystem _turfs = default!;
    [Dependency] private readonly IRobustRandom _random = default!;

    private static readonly Vector2[] Neighbors =
    [
        new(1, 0), new(1, 1), new(0, 1), new(-1, 1),
        new(-1, 0), new(-1, -1), new(0, -1), new(1, -1)
    ];

    private void OnDamage(EntityUid uid, StationBartenderComponent bar, DamageChangedEvent ev)
    {
        if (!ev.DamageIncreased || HasComp<ActorComponent>(uid) || !_mobs.IsAlive(uid))
            return;

        var now = _time.CurTime;
        if (bar.AlarmStarted == null)
        {
            bar.AlarmStarted = now;
            bar.NextWork = now;
            Stop(uid, bar);
            bar.LeisureTarget = null;
            bar.NextLeisureMove = now;
            if (bar.NextWarning <= now)
            {
                Say(uid, bar, Loc.GetString("ss220-bar-alarm"), true);
                bar.NextWarning = now + TimeSpan.FromSeconds(30);
            }
        }

        if (ev.Origin is {} source && source != uid && !TerminatingOrDeleted(source)
            && HasComp<MobStateComponent>(source) && !HasComp<StationBartenderComponent>(source))
            bar.Aggressor = source;

        bar.CalmAt = now + TimeSpan.FromSeconds(6);
    }

    private bool HandleAlarm(EntityUid uid, StationBartenderComponent bar, TimeSpan now)
    {
        if (bar.AlarmStarted == null)
            return false;

        if (now >= bar.CalmAt)
        {
            EndAlarm(uid, bar, now);
            return false;
        }

        var threat = bar.Aggressor;
        if (threat is {} other && (TerminatingOrDeleted(other) || !_mobs.IsAlive(other)
            || !_interaction.InRangeUnobstructed(uid, other, bar.BarRadius, CollisionGroup.Opaque)))
            threat = null;

        if (bar.OwnsDefense)
        {
            if (threat is {} target && now < bar.NextLeisureMove
                && TryComp<NPCMeleeCombatComponent>(uid, out var melee) && melee.Target == target
                && _interaction.InRangeUnobstructed(uid, target, Reach))
                return true;

            StopDefense(uid, bar);
            bar.NextLeisureMove = now;
        }

        if (Moving(uid, bar, now) || now < bar.NextLeisureMove)
            return true;

        if (PickNeighbor(uid, bar, threat, RetreatRadius(bar), out var destination))
        {
            Move(uid, bar, destination, now);
            bar.NextLeisureMove = now + TimeSpan.FromSeconds(1.5);
        }
        else if (threat is {} assailant && _interaction.InRangeUnobstructed(uid, assailant, Reach)
            && bar.Home is {} home && Distance(home, uid) <= RetreatRadius(bar)
            && !HasComp<NPCMeleeCombatComponent>(uid))
        {
            // No retreat on this side of the counter. Defend only while the attacker is in reach.
            var melee = EnsureComp<NPCMeleeCombatComponent>(uid);
            melee.Target = assailant;
            bar.OwnsDefense = true;
            bar.NextLeisureMove = now + TimeSpan.FromSeconds(2);
        }
        else
            bar.NextLeisureMove = now + TimeSpan.FromSeconds(1.5);

        return true;
    }

    private static float RetreatRadius(StationBartenderComponent bar) => Math.Clamp(bar.BarRadius, 1f, 4f);

    private void StopDefense(EntityUid uid, StationBartenderComponent bar)
    {
        if (!bar.OwnsDefense)
            return;

        bar.OwnsDefense = false;
        RemComp<NPCMeleeCombatComponent>(uid);
    }

    private void EndAlarm(EntityUid uid, StationBartenderComponent bar, TimeSpan now)
    {
        StopDefense(uid, bar);
        StopLeisure(uid, bar);
        if (bar.AlarmStarted is {} began && bar.Customer != null)
        {
            var paused = now - began;
            bar.Deadline += paused;
            if (bar.VendDeadline != null)
                bar.VendDeadline += paused;
        }

        bar.AlarmStarted = null;
        bar.Aggressor = null;
        bar.NextLeisureMove = now + TimeSpan.FromSeconds(2);
    }

    private void Idle(EntityUid uid, StationBartenderComponent bar, TimeSpan now)
    {
        if (bar.Home is not {} home || Moving(uid, bar, now) || now < bar.NextLeisureMove)
            return;

        var radius = Math.Clamp(bar.IdleRadius, 0f, Math.Max(0f, bar.BarRadius));
        var distance = Distance(home, uid);
        if (!float.IsFinite(distance))
            return;

        if (distance > Math.Max(.55f, radius))
        {
            Move(uid, bar, home, now);
            bar.NextLeisureMove = now + TimeSpan.FromSeconds(9);
            return;
        }

        bar.NextLeisureMove = now + TimeSpan.FromSeconds(_random.NextFloat(4f, 10f));
        if (radius >= 1 && PickNeighbor(uid, bar, null, radius, out var destination))
            Move(uid, bar, destination, now);
    }

    private bool PickNeighbor(EntityUid uid, StationBartenderComponent bar, EntityUid? threat,
        float radius, out EntityCoordinates destination)
    {
        destination = default;
        var at = Transform(uid).Coordinates;
        if (bar.Home is not {} home || !_turfs.TryGetTileRef(at, out var here))
            return false;

        var first = _random.Next(Neighbors.Length);
        var best = threat is {} source ? Distance(at, source) + .15f : 0f;
        var found = false;
        for (var i = 0; i < Neighbors.Length; i++)
        {
            var candidate = at.Offset(Neighbors[(first + i) % Neighbors.Length]);
            if (!home.TryDistance(EntityManager, candidate, out var fromHome) || fromHome > radius
                || !_turfs.TryGetTileRef(candidate, out var tile) || tile.Value.GridUid != here.Value.GridUid
                || _turfs.IsSpace(tile.Value) || _turfs.IsTileBlocked(tile.Value, CollisionGroup.MobMask)
                || !_interaction.InRangeUnobstructed(uid, candidate, 1.5f, CollisionGroup.MobMask))
                continue;

            if (threat == null)
            {
                destination = candidate;
                return true;
            }

            var score = Distance(candidate, threat.Value);
            if (!float.IsFinite(score) || score <= best)
                continue;

            found = true;
            best = score;
            destination = candidate;
        }

        return found;
    }

    private void Move(EntityUid uid, StationBartenderComponent bar, EntityCoordinates destination, TimeSpan now)
    {
        bar.LeisureTarget = destination;
        bar.MoveDeadline = now + TimeSpan.FromSeconds(5);
        _steering.Register(uid, destination).Range = .3f;
    }

    private bool Moving(EntityUid uid, StationBartenderComponent bar, TimeSpan now)
    {
        if (bar.LeisureTarget == null)
            return false;

        if (now < bar.MoveDeadline && TryComp<NPCSteeringComponent>(uid, out var route)
            && route.Status == SteeringStatus.Moving)
            return true;

        StopLeisure(uid, bar);
        return false;
    }

    private void StopLeisure(EntityUid uid, StationBartenderComponent bar)
    {
        if (bar.LeisureTarget == null)
            return;

        bar.LeisureTarget = null;
        Stop(uid, bar);
    }
}
