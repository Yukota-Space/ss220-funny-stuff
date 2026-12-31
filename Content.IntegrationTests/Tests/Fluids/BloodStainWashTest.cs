using System.Linq;
using Content.IntegrationTests.Fixtures;
using Content.Server.SS220.Blood;
using Content.Shared.Chemistry;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.FixedPoint;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Inventory;
using Content.Shared.SS220.Blood;
using Content.Shared.Verbs;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests.Fluids;

[TestFixture]
public sealed class BloodStainWashTest : GameTest
{
    [Test]
    public async Task SelfRinseConsumesWaterAndCleansSkinAndArmorOnlyOnce()
    {
        var map = await Pair.CreateTestMap();
        await Server.WaitAssertion(() =>
        {
            var target = SEntMan.SpawnEntity("MobHuman", map.GridCoords);
            var armor = SEntMan.SpawnEntity("ClothingOuterArmorBasic", map.GridCoords);
            var beaker = SEntMan.SpawnEntity("Beaker", map.GridCoords);
            var inventory = Server.System<InventorySystem>();
            Assert.That(inventory.TryEquip(target, armor, "outerClothing", silent: true, force: true), Is.True);
            var hit = new WoundBloodLostEvent(new Solution("Blood", 3), null);
            SEntMan.EventBus.RaiseLocalEvent(target, ref hit);
            var skin = SEntMan.GetComponent<BloodStainComponent>(target);
            var fabric = SEntMan.GetComponent<BloodStainComponent>(armor);
            Assert.That(skin.Coverage, Is.GreaterThan(0));
            Assert.That(fabric.Coverage, Is.GreaterThan(skin.Coverage));

            skin.Coverage = fabric.Coverage = 1f;
            fabric.Dried = true;
            var wound = SEntMan.GetComponent<WetWoundBloodComponent>(target);
            var priorWound = wound.Amount;

            var reactive = Server.System<ReactiveSystem>();
            reactive.DoEntityReaction(target, new Solution("Water", 5), ReactionMethod.Ingestion);
            Assert.That(skin.Coverage, Is.EqualTo(1f));
            Assert.That(fabric.Coverage, Is.EqualTo(1f));

            var solutions = Server.System<SharedSolutionContainerSystem>();
            Assert.That(solutions.TryGetSolution(beaker, "beaker", out var liquid), Is.True);
            Assert.That(solutions.TryAddReagent(liquid!.Value, "Water", 3), Is.True);
            Assert.That(Server.System<SharedHandsSystem>().TryPickupAnyHand(target, beaker), Is.True);
            var verbs = Server.System<SharedVerbSystem>();
            var rinseName = Loc.GetString("blood-trace-rinse-verb");
            var rinse = verbs.GetLocalVerbs(target, target, typeof(Verb)).Single(v => v.Text == rinseName);
            rinse.Act!.Invoke();
            Assert.That(liquid.Value.Comp.Solution.Volume, Is.EqualTo(FixedPoint2.Zero));
            Assert.That(skin.Coverage, Is.EqualTo(0.7f).Within(0.0001f));
            Assert.That(fabric.Coverage, Is.EqualTo(0.82f).Within(0.0001f));
            Assert.That(wound.Amount, Is.EqualTo(priorWound));
            Assert.That(verbs.GetLocalVerbs(target, target, typeof(Verb)).Any(v => v.Text == rinseName), Is.False);

            reactive.DoEntityReaction(armor, new Solution("SpaceCleaner", 2), ReactionMethod.Touch);
            Assert.That(fabric.Coverage, Is.Zero);
            Assert.That(skin.Coverage, Is.EqualTo(0.7f).Within(0.0001f));
        });
    }

    [Test]
    public async Task DriedStainFadesWhileActiveWoundIsUnchanged()
    {
        var map = await Pair.CreateTestMap();
        EntityUid target = default;
        await Server.WaitPost(() =>
        {
            target = SEntMan.SpawnEntity("ClothingOuterArmorBasic", map.GridCoords);
            var stain = SEntMan.EnsureComponent<BloodStainComponent>(target);
            stain.Coverage = 0.8f;
            var timer = SEntMan.EnsureComponent<BloodStainDryingComponent>(target);
            timer.DryAt = timer.LastFade = Server.ResolveDependency<IGameTiming>().CurTime - TimeSpan.FromSeconds(36);
            SEntMan.EnsureComponent<WetWoundBloodComponent>(target).Amount = 0.5f;
        });

        await Server.WaitRunTicks(320);
        await Server.WaitAssertion(() =>
        {
            var stain = SEntMan.GetComponent<BloodStainComponent>(target);
            Assert.That(stain.Dried, Is.True);
            Assert.That(stain.Coverage, Is.InRange(0.5f, 0.71f));
            Assert.That(SEntMan.GetComponent<WetWoundBloodComponent>(target).Amount, Is.EqualTo(0.5f));

            var timer = SEntMan.GetComponent<BloodStainDryingComponent>(target);
            timer.LastFade -= TimeSpan.FromMinutes(7);
            SEntMan.EnsureComponent<BloodStainEvidenceComponent>(target).Donors.Add("test donor");
        });

        await Server.WaitRunTicks(320);
        await Server.WaitAssertion(() =>
        {
            Assert.That(Server.System<BloodTraceSystem>().HasStain(target), Is.False);
            Assert.That(SEntMan.HasComponent<BloodStainEvidenceComponent>(target), Is.False);
            Assert.That(SEntMan.HasComponent<BloodStainDryingComponent>(target), Is.False);
            Assert.That(SEntMan.GetComponent<WetWoundBloodComponent>(target).Amount, Is.EqualTo(0.5f));
        });
    }
}
