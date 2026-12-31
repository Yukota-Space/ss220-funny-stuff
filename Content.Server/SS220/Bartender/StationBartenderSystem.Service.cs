// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Server.Chemistry.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.NPC.Components;
using Content.Server.VendingMachines;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.FixedPoint;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.Nutrition.Components;
using Content.Shared.Placeable;
using Content.Shared.Storage;
using Content.Shared.VendingMachines;
using Robust.Shared.Map;
using Robust.Shared.Player;

namespace Content.Server.SS220.Bartender;

public sealed partial class StationBartenderSystem
{
    [Dependency] private readonly VendingMachineSystem _vendors = default!;
    [Dependency] private readonly PowerReceiverSystem _power = default!;
    [Dependency] private readonly SolutionTransferSystem _transfer = default!;
    [Dependency] private readonly OpenableSystem _openable = default!;
    [Dependency] private readonly ShakeableSystem _shaking = default!;

    private void Work(EntityUid uid, StationBartenderComponent bar, TimeSpan now)
    {
        if (bar.Customer == null)
        {
            if (bar.Glass != null || bar.Mixer != null)
                Finish(uid, bar);
            if (bar.Orders.TryDequeue(out var order))
            {
                var counter = CounterFor(uid, bar, order.Customer);
                if (counter == null || !_prototypes.TryIndex<ReagentPrototype>(order.Drink, out var drink))
                    return;
                if (!Plan(uid, bar, order.Drink))
                {
                    Say(uid, bar, Loc.GetString("ss220-bar-stock", ("drink", drink.LocalizedName)), true);
                    Finish(uid, bar);
                    return;
                }
                bar.Customer = order.Customer;
                bar.Counter = counter;
                bar.Drink = order.Drink;
                bar.Deadline = now + TimeSpan.FromSeconds(55);
                Say(uid, bar, Loc.GetString("ss220-bar-accept", ("drink", drink.LocalizedName)));
            }
            else
            {
                if (bar.Home is {} home && Distance(home, uid) > .55f)
                {
                    if (TryComp<NPCSteeringComponent>(uid, out var route) && route.Status == SteeringStatus.NoPath
                        && now >= bar.NextReturnRetry)
                    {
                        _steering.Unregister(uid, route);
                        bar.NextReturnRetry = now + TimeSpan.FromSeconds(8);
                    }
                    _steering.Register(uid, home).Range = .45f;
                }
                else
                    Stop(uid, bar);
                return;
            }
        }

        var player = bar.Customer.Value;
        if (now >= bar.Deadline || !HasComp<ActorComponent>(player) || !_mobs.IsAlive(player)
            || Distance(bar.Home!.Value, player) > bar.BarRadius + 1)
        {
            Cancel(uid, bar);
            return;
        }

        if (bar.Glass is not {} glass)
        {
            FindGlass(uid, bar);
            return;
        }
        if (!_hands.IsHolding(uid, glass) || bar.Mixer is {} ownedMixer && !_hands.IsHolding(uid, ownedMixer))
        {
            Cancel(uid, bar);
            return;
        }

        var vessel = bar.Mixer ?? glass;
        if (!_solutions.TryGetRefillableSolution(vessel, out var destination, out var liquid))
        {
            Cancel(uid, bar);
            return;
        }
        if (bar.PourIndex < bar.Pours.Count)
        {
            var pour = bar.Pours[bar.PourIndex];
            if (!TryComp<StorageComponent>(pour.Machine, out var storage) || !storage.StoredItems.ContainsKey(pour.Bottle)
                || !_power.IsPowered(pour.Machine) || _containers.IsEntityOrParentInContainer(pour.Machine)
                || !_solutions.TryGetDrainableSolution(pour.Bottle, out var src, out var bottle)
                || bottle.Volume < pour.Amount || bottle.Contents.Count != 1 || bottle.GetTotalPrototypeQuantity(pour.Reagent) != bottle.Volume
                || liquid.AvailableVolume < pour.Amount)
            {
                Cancel(uid, bar);
                return;
            }
            if (!WalkTo(uid, bar, pour.Machine))
                return;
            _openable.SetOpen(pour.Bottle, true);
            if (_transfer.Transfer(new SolutionTransferData(uid, pour.Bottle, src.Value, vessel, destination.Value, pour.Amount)) != pour.Amount)
            {
                Cancel(uid, bar);
                return;
            }

            bar.PourIndex++;

            return;
        }

        var requested = bar.Drink!;
        if (bar.Mixer != null && !bar.ShakeStarted && liquid.GetTotalPrototypeQuantity(requested) < bar.Expected - .05f
            && TryComp<ShakeableComponent>(vessel, out var shaker))
        {
            if (!_shaking.TryStartShake((vessel, shaker), uid))
            {
                Cancel(uid, bar);
                return;
            }
            bar.ShakeStarted = true;
            bar.NextWork = now + shaker.ShakeDuration + TimeSpan.FromSeconds(.3);
            return;
        }
        if (liquid.GetTotalPrototypeQuantity(requested) < bar.Expected - .05f
            || liquid.Volume - liquid.GetTotalPrototypeQuantity(requested) > .05f)
        {
            Cancel(uid, bar);
            return;
        }
        if (bar.Mixer != null)
        {
            if (!_solutions.TryGetDrainableSolution(vessel, out var src, out var finished)
                || !_solutions.TryGetRefillableSolution(glass, out var dst, out var serving)
                || serving.Volume != 0 || serving.AvailableVolume < finished.Volume)
            {
                Cancel(uid, bar);
                return;
            }
            var volume = finished.Volume;
            if (_transfer.Transfer(new SolutionTransferData(uid, vessel, src.Value, glass, dst.Value, volume)) != volume)
            {
                Cancel(uid, bar);
                return;
            }
            bar.Mixer = null;
        }

        Serve(uid, bar, player, glass);
    }

    private void FindGlass(EntityUid uid, StationBartenderComponent bar)
    {
        bar.Nearby.Clear();
        _lookup.GetEntitiesInRange(bar.Home!.Value, bar.BarRadius, bar.Nearby, LookupFlags.Static | LookupFlags.Dynamic);
        var at = Transform(uid).Coordinates;
        EntityUid? glass = null;
        EntityUid? vendor = null;
        foreach (var entity in bar.Nearby)
        {
            if (_containers.IsEntityOrParentInContainer(entity))
                continue;
            if (HasComp<TransformableContainerComponent>(entity) && _solutions.TryGetRefillableSolution(entity, out _, out var sol)
                && sol.Volume == 0 && sol.AvailableVolume >= bar.Expected)
            {
                if (glass == null || Distance(at, entity) < Distance(at, glass.Value))
                    glass = entity;
            }
            else if (TryComp<VendingMachineComponent>(entity, out var vend) && !vend.Broken
                && _power.IsPowered(entity) && vend.Inventory.TryGetValue("DrinkGlass", out var entry) && entry.Amount > 0
                && (vendor == null || Distance(at, entity) < Distance(at, vendor.Value)))
                vendor = entity;
        }

        if (glass is {} empty)
        {
            if (WalkTo(uid, bar, empty) && _hands.TryPickupAnyHand(uid, empty))
                bar.Glass = empty;
            return;
        }
        if (bar.VendDeadline is {} waiting)
        {
            if (_time.CurTime >= waiting)
                Cancel(uid, bar, "ss220-bar-glass");
            return;
        }
        if (vendor is not {} machine)
        {
            Cancel(uid, bar, "ss220-bar-glass");
            return;
        }
        if (!WalkTo(uid, bar, machine))
            return;

        var component = Comp<VendingMachineComponent>(machine);
        if (component.Ejecting)
            return;
        if (!_vendors.IsAuthorized(machine, uid, component))
        {
            Cancel(uid, bar, "ss220-bar-glass");
            return;
        }
        _vendors.AuthorizedVend(machine, uid, InventoryType.Regular, "DrinkGlass", component);
        bar.VendDeadline = _time.CurTime + component.EjectDelay + TimeSpan.FromSeconds(4);
    }

    private void Serve(EntityUid uid, StationBartenderComponent bar, EntityUid player, EntityUid glass)
    {
        var counter = CounterFor(uid, bar, player);
        if (counter == null)
        {
            if (bar.Counter is {} last && !TerminatingOrDeleted(last))
                WalkTo(uid, bar, last);
            return;
        }

        bar.Counter = counter;
        if (!WalkTo(uid, bar, counter.Value))
            return;
        var surface = Comp<PlaceableSurfaceComponent>(counter.Value);
        var location = Transform(counter.Value).Coordinates.Offset(surface.PositionOffset);
        if (!_hands.TryDrop(uid, glass, location))
            return;
        if (_interaction.InRangeUnobstructed(uid, player, 1.25f)
            && _interaction.InRangeUnobstructed(player, glass, 1.25f))
            _hands.TryPickupAnyHand(player, glass);

        var patron = EnsureComp<BarRegularComponent>(player);
        if (!patron.Visits.TryGetValue(uid, out var visit))
        {
            if (patron.Visits.Count >= 8)
            {
                EntityUid? oldest = null;
                var earliest = TimeSpan.MaxValue;
                foreach (var (other, previous) in patron.Visits)
                {
                    if (oldest == null || previous.LastServed < earliest)
                    {
                        earliest = previous.LastServed;
                        oldest = other;
                    }
                }
                if (oldest != null)
                    patron.Visits.Remove(oldest.Value);
            }
            patron.Visits.Add(uid, visit = new());
        }
        var sameAsLast = visit.LastDrink == bar.Drink;
        visit.LastDrink = bar.Drink!;
        visit.LastServed = _time.CurTime;
        visit.AwaySince = null;
        var name = _prototypes.Index<ReagentPrototype>(bar.Drink!).LocalizedName;
        if (!sameAsLast && !HasComp<Content.Shared.SS220.Bartender.BarConversationComponent>(player))
        {
            Say(uid, bar, Loc.GetString("ss220-bar-deliver", ("drink", name)), true);
            OpenPrompt(uid, player, false);
        }
        else
            Say(uid, bar, Loc.GetString("ss220-bar-deliver-short", ("drink", name)), true);
        bar.Glass = null;
        Finish(uid, bar);
    }

    private void ReturnRemainder(EntityUid uid, StationBartenderComponent bar)
    {
        if (bar.Mixer is not {} mixer || bar.Glass is not {} glass || !_hands.IsHolding(uid, mixer)
            || !_hands.IsHolding(uid, glass) || !_solutions.TryGetDrainableSolution(mixer, out var src, out var leftover)
            || leftover.Volume <= 0 || !_solutions.TryGetRefillableSolution(glass, out var dst, out var serving)
            || serving.AvailableVolume < leftover.Volume)
            return;
        _transfer.Transfer(new SolutionTransferData(uid, mixer, src.Value, glass, dst.Value, leftover.Volume));
    }

    private void Cancel(EntityUid uid, StationBartenderComponent bar, string message = "ss220-bar-interrupted")
    {
        if (bar.Customer is {} player && CustomerAtBar(uid, bar, player))
            Say(uid, bar, Loc.GetString(message), true);
        Finish(uid, bar);
    }
}
