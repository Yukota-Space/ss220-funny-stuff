using System.Numerics;
using Content.IntegrationTests.Fixtures;
using Content.Server.Decals;
using Content.Server.Fluids.EntitySystems;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Decals;
using Content.Shared.FixedPoint;
using Content.Shared.Fluids;
using Content.Shared.Interaction;
using Content.Shared.Maps;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests.Fluids;

[TestFixture]
public sealed class MopDecalTest : GameTest
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task WetMopRemovesOnlyCleanableDecals(bool waterPuddle)
    {
        var map = await Pair.CreateTestMap();
        await Server.WaitAssertion(() =>
        {
            var decals = Server.System<DecalSystem>();
            var fluids = Server.System<PuddleSystem>();
            var solutions = Server.System<SharedSolutionContainerSystem>();
            var center = Server.System<TurfSystem>().GetTileCenter(map.Tile);
            var grid = map.Tile.GridUid;
            var mop = SEntMan.SpawnEntity("MopItem", center);
            var user = SEntMan.SpawnEntity(null, center);
            var component = SEntMan.GetComponent<AbsorbentComponent>(mop);

            var origin = center.Position - new Vector2(0.5f);

            Assert.That(decals.TryAddDecal(new Decal(origin, "BloodTraceBootL", null, Angle.Zero, 2, true), center, out var footprint), Is.True);
            Assert.That(decals.TryAddDecal(new Decal(origin, "BloodTraceSmear", null, Angle.Zero, 2, true), center, out var smear), Is.True);
            Assert.That(decals.TryAddDecal(new Decal(origin, "BloodTraceDrops0", null, Angle.Zero, 2, false), center, out var permanent), Is.True);

            EntityUid? target = null;
            if (waterPuddle)
            {
                Assert.That(fluids.TrySpillAt(center, new Solution("Water", 20), out var puddle), Is.True);
                target = puddle;
            }

            Assert.That(solutions.TryGetSolution(mop, component.SolutionName, out var solution, out var mopSolution), Is.True); // SS220-build-fix: fetch solution via system API
            SEntMan.EventBus.RaiseLocalEvent(mop, new AfterInteractEvent(user, mop, target, center, true));
            Assert.That(decals.HasDecal(grid, footprint), Is.True);
            Assert.That(solutions.TryAddReagent(solution.Value, "Water", 5), Is.True);

            SEntMan.EventBus.RaiseLocalEvent(mop, new AfterInteractEvent(user, mop, target, center, false));
            Assert.That(decals.HasDecal(grid, smear), Is.True);
            SEntMan.EventBus.RaiseLocalEvent(mop, new AfterInteractEvent(user, mop, target, center, true));

            Assert.That(decals.HasDecal(grid, footprint), Is.False);
            Assert.That(decals.HasDecal(grid, smear), Is.False);
            Assert.That(decals.HasDecal(grid, permanent), Is.True);
            Assert.That(mopSolution.GetTotalPrototypeQuantity("Water"), Is.EqualTo(FixedPoint2.New(4))); // SS220-build-fix: avoid direct solution component access
        });
    }
}
