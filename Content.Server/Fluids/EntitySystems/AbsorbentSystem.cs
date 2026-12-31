using System.Numerics;
using Content.Server.Decals;
using Content.Shared.Chemistry.Components;
using Content.Shared.Decals;
using Content.Shared.FixedPoint;
using Content.Shared.Fluids;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.Fluids.EntitySystems;

public sealed class AbsorbentSystem : SharedAbsorbentSystem
{
    [Dependency] private readonly DecalSystem _decals = default!;
    [Dependency] private readonly EntityLookupSystem _lookup = default!;

    private static readonly FixedPoint2 DecalCleanCost = FixedPoint2.New(0.5f);

    protected override bool TryCleanFloorDecals(Entity<AbsorbentComponent> absorbEnt,
        Entity<SolutionComponent> solution, EntityUid user, EntityCoordinates coordinates)
    {
        if (!absorbEnt.Comp.UseAbsorberSolution)
            return false;

        if (TransformSystem.GetGrid(coordinates) is not { } gridUid ||
            !TryComp(gridUid, out MapGridComponent? grid) ||
            !TryComp(gridUid, out DecalGridComponent? decals) ||
            !MapSystem.TryGetTileRef(gridUid, grid, coordinates, out var tile) ||
            tile.Tile.IsEmpty)
            return false;

        var contents = solution.Comp.Solution;
        var reagents = Puddle.GetAbsorbentReagents(contents);
        var available = FixedPoint2.Min(contents.GetTotalPrototypeQuantity(reagents), absorbEnt.Comp.PickupAmount);
        if (available < DecalCleanCost)
            return false;

        var bounds = _lookup.GetLocalBounds(tile, grid.TileSize).Translated(new Vector2(-0.5f));
        var cost = FixedPoint2.Zero;
        foreach (var (id, decal) in _decals.GetDecalsIntersecting(gridUid, bounds, decals))
        {
            if (!decal.Cleanable)
                continue;
            if (cost + DecalCleanCost > available)
                break;
            if (_decals.RemoveDecal(gridUid, id, decals))
                cost += DecalCleanCost;
        }

        if (cost == FixedPoint2.Zero)
            return false;

        contents.SplitSolutionWithOnly(cost, reagents);
        SolutionContainer.UpdateChemicals(solution);
        AudioSystem.PlayPvs(absorbEnt.Comp.PickupSound, coordinates);
        return true;
    }
}
