using Content.Shared.Chemistry;
using Content.Shared.Chemistry.Components;
using Content.Shared.FixedPoint;
using Content.Shared.Fluids.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Humanoid;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.SS220.Blood;
using Content.Shared.Verbs;

namespace Content.Server.SS220.Blood;

public sealed partial class BloodTraceSystem
{
    [Dependency] private readonly SharedHandsSystem _hands = default!;
    [Dependency] private readonly OpenableSystem _openable = default!;
    [Dependency] private readonly ReactiveSystem _reactive = default!;

    private void InitializeRinsing()
    {
        SubscribeLocalEvent<HumanoidProfileComponent, GetVerbsEvent<Verb>>(OnWearerRinseVerb);
        SubscribeLocalEvent<BloodStainComponent, GetVerbsEvent<Verb>>(OnItemRinseVerb);
    }

    private void OnStainReaction(Entity<BloodStainComponent> item, ref ReactionEntityEvent args)
    {
        if (args.Method == ReactionMethod.Touch && !HasComp<HumanoidProfileComponent>(item))
            WashSurface(item, args, false);
    }

    private void OnWearerReaction(Entity<HumanoidProfileComponent> wearer, ref ReactionEntityEvent args)
    {
        if (args.Method != ReactionMethod.Touch || args.Reagent.ID is not ("Water" or "SpaceCleaner"))
            return;

        WashSurface(wearer, args, true);
        foreach (var slot in ExposedSlots)
        {
            if (_inventory.TryGetSlotEntity(wearer, slot, out var item))
                WashSurface(item.Value, args, true);
        }
    }

    private void WashSurface(EntityUid target, in ReactionEntityEvent args, bool worn)
    {
        var rate = args.Reagent.ID switch
        {
            "SpaceCleaner" => worn ? 0.42f : 0.55f,
            "Water" => TryComp<BloodStainComponent>(target, out var stain) && stain.Dried ? 0.06f : 0.1f,
            _ => 0f
        };
        if (rate > 0f)
            Clean(target, (float) args.ReagentQuantity.Quantity * rate);
    }

    private void OnWearerRinseVerb(Entity<HumanoidProfileComponent> target, ref GetVerbsEvent<Verb> args)
    {
        AddRinseVerb(target, args);
    }

    private void OnItemRinseVerb(Entity<BloodStainComponent> target, ref GetVerbsEvent<Verb> args)
    {
        if (!HasComp<HumanoidProfileComponent>(target))
            AddRinseVerb(target, args);
    }

    private bool HasWashableBlood(EntityUid target)
    {
        if (HasStain(target))
            return true;

        if (HasComp<HumanoidProfileComponent>(target))
        {
            foreach (var slot in ExposedSlots)
            {
                if (_inventory.TryGetSlotEntity(target, slot, out var item) && HasStain(item.Value))
                    return true;
            }
        }

        return false;
    }

    private bool TryGetRinseWater(EntityUid container, out Entity<SolutionComponent> source, out FixedPoint2 dose)
    {
        source = default;
        dose = FixedPoint2.Zero;
        if (!TryComp(container, out SpillableComponent? spillable) || _openable.IsClosed(container) ||
            !_solutions.TryGetSolution(container, spillable.SolutionName, out var soln, out var solution) ||
            solution.Volume <= FixedPoint2.Zero || solution.GetTotalPrototypeQuantity("Water") != solution.Volume)
            return false;

        source = soln.Value;
        dose = FixedPoint2.Min(10, solution.Volume);
        return true;
    }

    private void AddRinseVerb(EntityUid target, GetVerbsEvent<Verb> args)
    {
        if (!args.CanAccess || !args.CanInteract || args.Using is not { } container || container == target ||
            !TryGetRinseWater(container, out _, out _) || !HasWashableBlood(target))
            return;

        var user = args.User;
        args.Verbs.Add(new Verb
        {
            Text = Loc.GetString("blood-trace-rinse-verb"),
            Act = () =>
            {
                if (_hands.GetActiveItem(user) != container || !_interaction.InRangeAndAccessible(user, target) ||
                    !HasWashableBlood(target) ||
                    !TryGetRinseWater(container, out var source, out var dose))
                    return;

                var water = _solutions.SplitSolution(source, dose);
                _reactive.DoEntityReaction(target, water, ReactionMethod.Touch);
            }
        });
    }
}
