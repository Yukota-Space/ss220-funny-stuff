// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidSystem
{
    private bool TryStartCombatReload(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, EntityUid target, EntityUid weapon, int rounds, float distance, TimeSpan now)
    {
        var state = npc.Comp;
        if (IsCombatGunDeferred(state, weapon, now) || rounds > 2
            || rounds > 0 && (state.Caution < 0.6f || distance < 3.75f || now < state.NextReloadSurvey))
            return false;

        var minimum = rounds == 0 ? 1 : 3;
        if (!HasCompatibleMagazine(npc, weapon, minimum))
            return false;

        EntityCoordinates? cover = null;
        if (state.Caution > 0.45f && distance >= 1.65f && now >= state.NextReloadSurvey)
        {
            state.NextReloadSurvey = now + TimeSpan.FromSeconds(0.65);
            cover = PickReloadCover(npc, raid, xform, target, now);
        }

        if (rounds > 0 && cover == null)
            return false;

        state.ReloadWeapon = weapon;
        state.ReloadCover = cover;
        state.ReloadMinimumRounds = minimum;
        state.ReloadMoveUntil = now + TimeSpan.FromSeconds(2.4);
        return true;
    }

    private bool ContinueCombatReload(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid, TimeSpan now)
    {
        var state = npc.Comp;
        if (state.ReloadWeapon is not { } weapon)
            return false;

        if (TerminatingOrDeleted(weapon) || !IsPersonalItem(npc, weapon))
        {
            CancelCombatReload(state);
            return false;
        }

        if (state.ReloadUntil != default)
        {
            if (now < state.ReloadUntil)
                return true;

            CancelCombatReload(state);
            return false;
        }

        if (state.ReloadCover is { } cover)
        {
            if (now < state.ReloadMoveUntil && !IsRaidWaypointBlocked(state, cover) && !TryMoveTo(npc, raid, cover, 0.48f))
                return true;

            if (state.ReloadMinimumRounds > 1 && !SameRoutePoint(Transform(npc).Coordinates, cover, 0.6f))
            {
                CancelCombatReload(state);
                return false;
            }
        }

        state.ReloadCover = null;
        StopMoving(npc);
        if (now < state.NextAction || !CanStartAction(npc))
            return true;

        _combatMode.SetInCombatMode(npc, false);
        if (!TryReload(npc, weapon, state.ReloadMinimumRounds))
        {
            DeferCombatGun(state, weapon, now);
            CancelCombatReload(state);
            return false;
        }

        state.ReloadUntil = now + TimeSpan.FromSeconds(1.6f - state.CombatSkill * 0.68f);
        state.NextAction = state.ReloadUntil;
        return true;
    }

    private static void CancelCombatReload(AutonomousRaiderComponent state)
    {
        state.ReloadWeapon = null;
        state.ReloadCover = null;
        state.ReloadUntil = default;
    }

    private EntityCoordinates? PickReloadCover(Entity<AutonomousRaiderComponent> npc, AutonomousRaidComponent raid,
        TransformComponent xform, EntityUid target, TimeSpan now)
    {
        if (xform.GridUid is not { } gridUid || !TryComp(gridUid, out MapGridComponent? grid))
            return null;

        var center = _map.TileIndicesFor(gridUid, grid, xform.Coordinates);
        var hostile = _transform.GetWorldPosition(target);
        var start = _transform.GetWorldPosition(xform);
        var localStart = _transform.WithEntityId(xform.Coordinates, gridUid).Position;
        var slot = SearchSlot(npc.Owner, raid);
        var best = float.NegativeInfinity;
        EntityCoordinates? result = null;
        ReadSquadContacts(npc, raid, now);
        for (var i = 0; i < SearchDirections.Length * 2; i++)
        {
            var step = SearchDirections[i % SearchDirections.Length] * (1 + i / SearchDirections.Length);
            var index = center + step;
            if (IsBlockedStandingTile(gridUid, grid, index))
                continue;

            var point = _map.GridTileToLocal(gridUid, grid, index);
            if (IsRaidWaypointBlocked(npc.Comp, point)
                || !_interaction.InRangeUnobstructed(npc.Owner, point, 3.45f, ClearFireMask)
                || !CasualtyFloorSafe(point))
                continue;

            var world = _transform.ToMapCoordinates(point);
            var distance = Vector2.Distance(world.Position, hostile);
            if (distance < 1.75f || _interaction.InRangeUnobstructed(world, target, SightRange + 3f, ClearFireMask))
                continue;

            var score = distance * 0.42f - Vector2.Distance(world.Position, start)
                + ScoreSearchSpace(point, point.Position - localStart, slot) * 0.5f;
            if (score <= best)
                continue;

            best = score;
            result = point;
        }

        return result;
    }
}
