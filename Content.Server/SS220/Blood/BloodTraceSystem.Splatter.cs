// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Shared.Chemistry.Components;
using Content.Shared.Humanoid;
using Content.Shared.Interaction;
using Content.Shared.Movement.Pulling.Systems;
using Content.Shared.Physics;
using Content.Shared.SS220.Medical;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.SS220.Blood;

public sealed partial class BloodTraceSystem
{
    [Dependency] private readonly EntityLookupSystem _lookup = default!;
    [Dependency] private readonly SharedInteractionSystem _interaction = default!;
    [Dependency] private readonly PullingSystem _pulling = default!;

    private const float SplashRange = 1.45f;
    private const CollisionGroup SplashObstacles = CollisionGroup.Impassable | CollisionGroup.InteractImpassable;
    private readonly HashSet<Entity<HumanoidProfileComponent>> _splashCandidates = new();

    private void StainTorso(EntityUid wearer, Color color, float coverage, TimeSpan now, Solution sample)
    {
        if (_inventory.TryGetSlotEntity(wearer, "outerClothing", out var item) ||
            _inventory.TryGetSlotEntity(wearer, "jumpsuit", out item))
        {
            Stain(item.Value, color, coverage, now, sample);
            coverage *= 0.25f;
        }

        Stain(wearer, color, coverage, now, sample);
    }

    private void AddWetWound(EntityUid uid, Color blood, float volume, TimeSpan now)
    {
        var surface = EnsureComp<WetWoundBloodComponent>(uid);
        var previous = now < surface.DryAt ? surface.Amount : 0f;
        if (previous == 0f)
            surface.DragDistance = 0f;

        var addition = Math.Clamp(volume * 0.18f, 0.045f, 0.8f);
        surface.Color = previous > 0f
            ? Color.InterpolateBetween(surface.Color, blood, addition / (previous + addition))
            : blood;
        surface.Amount = MathF.Min(1f, previous + addition);
        surface.DryAt = now + TimeSpan.FromSeconds(45);
    }

    private bool TryGetImpactDirection(EntityCoordinates wound, EntityUid? origin, out Vector2 direction)
    {
        direction = Vector2.Zero;
        if (origin is not { } attacker || !TryComp(attacker, out TransformComponent? source))
            return false;

        var woundMap = _transform.ToMapCoordinates(wound);
        var originMap = _transform.ToMapCoordinates(source.Coordinates);
        var delta = woundMap.Position - originMap.Position;
        if (woundMap.MapId != originMap.MapId || delta.LengthSquared() is < 0.04f or > 400f)
            return false;

        direction = Vector2.Normalize(delta);
        return true;
    }

    private void SpreadImpact(EntityUid source, EntityUid attacker, EntityCoordinates wound, Vector2 direction,
        Color blood, float volume, TimeSpan now, Solution sample)
    {
        var world = _transform.ToMapCoordinates(wound);
        _splashCandidates.Clear();
        _lookup.GetEntitiesInRange(world, SplashRange, _splashCandidates, LookupFlags.Dynamic);
        foreach (var witness in _splashCandidates)
        {
            if (witness.Owner == source || _containers.IsEntityInContainer(witness) ||
                !_interaction.InRangeUnobstructed(source, witness.Owner, SplashRange, SplashObstacles))
                continue;

            var delta = _transform.GetWorldPosition(witness.Owner) - world.Position;
            var distance = delta.Length();
            var alignment = distance > 0.1f ? Vector2.Dot(delta / distance, direction) : 1f;
            var closeContact = witness.Owner == attacker && distance <= 0.95f;
            if (alignment < 0.35f && !closeContact)
                continue;

            var coverage = Math.Clamp(volume * 0.05f * (1f - 0.65f * distance / SplashRange), 0.016f, 0.2f);
            StainTorso(witness.Owner, blood, coverage, now, sample);
            if (closeContact && _inventory.TryGetSlotEntity(witness.Owner, "gloves", out var gloves))
                Stain(gloves.Value, blood, coverage, now, sample);
        }
    }

    private void TraceDragging(EntityUid wearer, EntityCoordinates position, EntityUid grid, MapGridComponent gridComp,
        Vector2 movement, float distance, TimeSpan now)
    {
        var crawling = TryComp(wearer, out PrecriticalCrawlComponent? crawl) && crawl.Active;
        if ((!crawling && !_pulling.IsPulled(wearer)) || !TryComp(wearer, out WetWoundBloodComponent? surface)
            || now >= surface.DryAt || surface.Amount < 0.075f)
            return;

        surface.DragDistance += distance;
        if (surface.DragDistance < 0.63f)
            return;

        surface.DragDistance = 0f;
        var local = _transform.WithEntityId(position, grid);
        if (!_map.TryGetTileRef(grid, gridComp, local, out var tile) || tile.Tile.IsEmpty)
            return;

        var heading = ToGridDirection(Vector2.Normalize(movement), position.EntityId, grid);
        var center = local.Position - heading * 0.13f;
        AddMark(tile, local, center, BloodMarkAngle(heading), "BloodTraceSmear", BloodMarkKind.Drag, surface.Color,
            Math.Clamp(0.19f + surface.Amount * 0.67f, 0f, 0.9f), now, 13);
        surface.Amount = MathF.Max(0f, surface.Amount * 0.86f - 0.048f);
    }

    private Vector2 ToGridDirection(Vector2 direction, EntityUid from, EntityUid grid)
    {
        return from == grid
            ? direction
            : (_transform.GetWorldRotation(from) - _transform.GetWorldRotation(grid)).RotateVec(direction);
    }

    private static Angle BloodMarkAngle(Vector2 direction)
    {
        return new Angle(MathF.Atan2(-direction.X, direction.Y));
    }
}
