// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Linq;
using System.Text.RegularExpressions;
using Content.Server.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reaction;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.FixedPoint;
using Content.Shared.Storage;
using Robust.Shared.ContentPack;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Markdown.Value;

namespace Content.Server.SS220.Bartender;

public sealed partial class StationBartenderSystem
{
    [Dependency] private readonly IResourceManager _resources = default!;
    [Dependency] private readonly SharedSolutionContainerSystem _solutions = default!;
    private readonly List<(string Alias, string Drink)> _names = new();
    private readonly Dictionary<string, List<ReactionPrototype>> _recipes = new();

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex DrinkIdWordBoundary();

    private void OnReload(PrototypesReloadedEventArgs ev)
    {
        if (!ev.WasModified<ReactionPrototype>() && !ev.WasModified<ReagentPrototype>())
            return;
        _names.Clear();
        _recipes.Clear();
    }

    private void EnsureMenu()
    {
        if (_names.Count > 0)
            return;
        var translations = new Dictionary<string, HashSet<string>>();
        foreach (var culture in new[] { "en-US", "ru-RU" })
        {
            foreach (var path in _resources.ContentFindFiles($"/Locale/{culture}/reagents/meta/consumable/drink"))
            {
                if (path.Extension != "ftl")
                    continue;
                using var reader = _resources.ContentFileReadText(path);
                while (reader.ReadLine() is {} line)
                {
                    var split = line.IndexOf('=');
                    if (!line.StartsWith("reagent-name-", StringComparison.Ordinal) || split < 1)
                        continue;
                    var value = line[(split + 1)..].Trim();
                    if (value.Length == 0 || value.Contains('{'))
                        continue;
                    var key = line[..split].TrimEnd();
                    if (!translations.TryGetValue(key, out var variants))
                        translations.Add(key, variants = new());
                    variants.Add(value);
                }
            }
        }

        var names = new HashSet<(string, string)>();
        foreach (var reagent in _prototypes.EnumeratePrototypes<ReagentPrototype>())
        {
            if (reagent.Abstract || reagent.Group != "Drinks")
                continue;
            names.Add((Words(reagent.LocalizedName), reagent.ID));
            names.Add((Words(reagent.ID), reagent.ID));
            names.Add((Words(DrinkIdWordBoundary().Replace(reagent.ID, " ")), reagent.ID));
            if (_prototypes.TryGetMapping(typeof(ReagentPrototype), reagent.ID, out var mapping)
                && mapping.TryGet("name", out ValueDataNode? name) && translations.TryGetValue(name.Value, out var aliases))
            {
                foreach (var alias in aliases)
                    names.Add((Words(alias), reagent.ID));
            }
        }
        _names.AddRange(names.Where(x => x.Item1.Length > 1).OrderByDescending(x => x.Item1.Length).ThenBy(x => x.Item2, StringComparer.Ordinal));

        foreach (var rx in _prototypes.EnumeratePrototypes<ReactionPrototype>().OrderBy(r => r.ID, StringComparer.Ordinal))
        {
            if (rx.Source || rx.Products.Count != 1 || rx.Reactants.Count == 0 || rx.Effects.Length != 0
                || rx.MinimumTemperature > 293.15f || rx.MaximumTemperature < 293.15f
                || rx.Reactants.Values.Any(r => r.Catalyst || r.Amount <= 0))
                continue;
            var product = rx.Products.First();
            if (product.Value <= 0)
                continue;
            if (!_recipes.TryGetValue(product.Key, out var list))
                _recipes.Add(product.Key, list = new());
            list.Add(rx);
        }
    }

    private bool Plan(EntityUid uid, StationBartenderComponent bar, string drink)
    {
        EnsureMenu();
        var stock = new List<(EntityUid Machine, EntityUid Bottle, string Reagent, FixedPoint2 Amount)>();
        bar.Nearby.Clear();
        _lookup.GetEntitiesInRange(bar.Home!.Value, bar.BarRadius, bar.Nearby, LookupFlags.Static | LookupFlags.Dynamic);
        foreach (var machine in bar.Nearby)
        {
            if (!HasComp<ReagentDispenserComponent>(machine) || !_power.IsPowered(machine)
                || !TryComp<StorageComponent>(machine, out var storage) || !IsBeverageDispenser(machine))
                continue;
            foreach (var bottle in storage.StoredItems.Keys)
            {
                if (!_solutions.TryGetDrainableSolution(bottle, out _, out var sol) || sol.Contents.Count != 1)
                    continue;
                var item = sol.Contents[0];
                stock.Add((machine, bottle, item.Reagent.Prototype, item.Quantity));
            }
        }
        stock.Sort((a, b) => a.Bottle.Id.CompareTo(b.Bottle.Id));
        bar.Mixer = null;
        foreach (var held in _hands.EnumerateHeld(uid))
        {
            if (HasComp<ReactionMixerComponent>(held) && _solutions.TryGetDrainableSolution(held, out _, out var sol) && sol.Volume == 0)
            {
                bar.Mixer = held;
                break;
            }
        }
        return TryPlanServing(bar, drink, stock, CompOrNull<ReactionMixerComponent>(bar.Mixer), _recipes);
    }

    internal static bool TryPlanServing(StationBartenderComponent bar, string drink,
        List<(EntityUid Machine, EntityUid Bottle, string Reagent, FixedPoint2 Amount)> stock,
        ReactionMixerComponent? mixer, IReadOnlyDictionary<string, List<ReactionPrototype>> recipes)
    {
        foreach (var size in new[] { 18, 12, 6, 3 })
        {
            var available = stock.Select(s => s.Amount).ToArray();
            bar.Pours.Clear();
            var budget = 128;
            if (Expand(drink, size, new HashSet<string>(), available, ref budget) && bar.Pours.Sum(p => p.Amount.Float()) <= 30)
            {
                bar.Expected = size;
                return true;
            }
        }
        bar.Pours.Clear();
        return false;

        bool Expand(string id, FixedPoint2 amount, HashSet<string> visiting, FixedPoint2[] available, ref int budget)
        {
            if (--budget < 0 || amount <= 0 || visiting.Count > 6 || !visiting.Add(id))
                return false;
            try
            {
                var needed = amount;
                for (var i = 0; i < stock.Count && needed > 0; i++)
                {
                    var entry = stock[i];
                    if (entry.Reagent != id || available[i] <= 0)
                        continue;
                    var take = FixedPoint2.Min(needed, available[i]);
                    bar.Pours.Add((entry.Machine, entry.Bottle, id, take));
                    available[i] -= take;
                    needed -= take;
                }
                if (needed <= 0)
                    return true;
                if (!recipes.TryGetValue(id, out var choices))
                    return false;

                foreach (var rx in choices)
                {
                    if (rx.MixingCategories != null && (mixer == null || rx.MixingCategories.Any(category => !mixer.ReactionTypes.Contains(category))))
                        continue;
                    var batches = needed / rx.Products[id];
                    if (batches <= 0 || rx.Quantized && batches != (int)batches)
                        continue;
                    var branch = (FixedPoint2[])available.Clone();
                    var before = bar.Pours.Count;
                    var success = true;
                    foreach (var (ingredient, ratio) in rx.Reactants)
                    {
                        if (Expand(ingredient, batches * ratio.Amount, visiting, branch, ref budget))
                            continue;
                        success = false;
                        break;
                    }
                    if (success)
                    {
                        branch.CopyTo(available, 0);
                        return true;
                    }
                    bar.Pours.RemoveRange(before, bar.Pours.Count - before);
                }
                return false;
            }
            finally
            {
                visiting.Remove(id);
            }
        }
    }

    private bool IsCounter(EntityUid uid)
    {
        if (MetaData(uid).EntityPrototype is not {} proto)
            return false;
        foreach (var (id, _) in _prototypes.EnumerateAllParents<EntityPrototype>(proto.ID, true))
        {
            if (id == "TableBase")
                return true;
        }
        return false;
    }

    private bool IsBeverageDispenser(EntityUid uid)
    {
        var proto = MetaData(uid).EntityPrototype;
        if (proto == null)
            return false;
        foreach (var (ancestor, _) in _prototypes.EnumerateAllParents<EntityPrototype>(proto.ID, true))
        {
            if (ancestor is "BoozeDispenserEmpty" or "SodaDispenserEmpty")
                return true;
        }
        return false;
    }
}
