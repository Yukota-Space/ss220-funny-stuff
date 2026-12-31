// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Server.Decals;
using Content.Server.Fluids.EntitySystems;
using Content.Shared.Body.Components;
using Content.Shared.Chemistry;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Decals;
using Content.Shared.FixedPoint;
using Content.Shared.Fluids.Components;
using Content.Shared.GameTicking;
using Content.Shared.Gravity;
using Content.Shared.Humanoid;
using Content.Shared.Inventory;
using Content.Shared.Movement.Components;
using Content.Shared.SS220.Blood;
using Content.Shared.Standing;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server.SS220.Blood;

public sealed partial class BloodTraceSystem : EntitySystem
{
    [Dependency] private readonly DecalSystem _decals = default!;
    [Dependency] private readonly PuddleSystem _puddles = default!;
    [Dependency] private readonly SharedSolutionContainerSystem _solutions = default!;
    [Dependency] private readonly SharedMapSystem _map = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly SharedContainerSystem _containers = default!;
    [Dependency] private readonly SharedGravitySystem _gravity = default!;
    [Dependency] private readonly StandingStateSystem _standing = default!;
    [Dependency] private readonly InventorySystem _inventory = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;
    [Dependency] private readonly IRobustRandom _random = default!;
    [Dependency] private readonly IGameTiming _timing = default!;

    private const float StepLength = 0.62f;
    private const int MaxMarks = 4096;
    private const int MaxStainDonors = 8;
    private static readonly string[] DropletMarks = ["BloodTraceDrops0", "BloodTraceDrops1", "BloodTraceDrops2"];
    private static readonly string[] ExposedSlots =
        ["outerClothing", "jumpsuit", "gloves", "shoes", "mask", "head", "eyes", "ears", "neck", "back", "belt"];
    private static readonly HashSet<string> PoolBlood =
        ["Blood", "InsectBlood", "CopperBlood", "AmmoniaBlood", "SulfurBlood", "ZombieBlood", "Slime", "Ichor", "Sap"];

    private readonly Dictionary<(EntityUid Grid, Vector2i Tile, BloodMarkKind Kind), FloorMark> _marks = new();
    private readonly List<(EntityUid Grid, Vector2i Tile, BloodMarkKind Kind)> _expiredMarks = new();
    private TimeSpan _nextMaintenance;

    private enum BloodMarkKind : byte
    {
        LeftFoot,
        RightFoot,
        Droplet,
        Impact,
        Drag
    }

    private sealed class FloorMark(uint id, TimeSpan updated, TimeSpan expires, Color tint)
    {
        public readonly uint Id = id;
        public readonly TimeSpan Updated = updated;
        public readonly TimeSpan Expires = expires;
        public readonly Color Tint = tint;
        public bool Dried;
    }

    public override void Initialize()
    {
        SubscribeLocalEvent<HumanoidProfileComponent, MoveEvent>(OnMoved);
        SubscribeLocalEvent<BloodstreamComponent, WoundBloodLostEvent>(OnBloodLost);
        SubscribeLocalEvent<BloodStainComponent, ReactionEntityEvent>(OnStainReaction);
        SubscribeLocalEvent<HumanoidProfileComponent, ReactionEntityEvent>(OnWearerReaction);
        InitializeRinsing();
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ => _marks.Clear());
    }

    private void OnMoved(Entity<HumanoidProfileComponent> wearer, ref MoveEvent args)
    {
        var old = args.OldPosition;
        var current = args.NewPosition;
        if (old.EntityId != current.EntityId || args.Component.GridUid is not { } grid ||
            !TryComp(grid, out MapGridComponent? gridComp))
            return;

        var delta = current.Position - old.Position;
        var square = delta.LengthSquared();
        if (square < 0.00001f || square > 1f || _containers.IsEntityInContainer(wearer) ||
            !TryComp(wearer, out PhysicsComponent? body) || body.BodyStatus != BodyStatus.OnGround ||
            _gravity.IsWeightless(wearer.Owner))
            return;

        var now = _timing.CurTime;
        var distance = MathF.Sqrt(square);
        if (_standing.IsDown(wearer.Owner))
        {
            TraceDragging(wearer.Owner, current, grid, gridComp, delta, distance, now);
            return;
        }

        if (!TryComp(wearer, out InputMoverComponent? mover) || mover.WishDir.LengthSquared() < 0.0001f)
            return;

        var stride = EnsureComp<BloodTrackStrideComponent>(wearer);
        stride.Distance += distance;
        stride.Direction += delta;
        if (stride.Distance < StepLength || now < stride.NextStep)
            return;

        var direction = stride.Direction.LengthSquared() > 0.0001f ? Vector2.Normalize(stride.Direction) : Vector2.Normalize(delta);
        stride.Direction = Vector2.Zero;
        stride.Distance = 0f;
        stride.NextStep = now + TimeSpan.FromSeconds(0.075);
        stride.Left = !stride.Left;
        var local = _transform.WithEntityId(current, grid);
        if (!_map.TryGetTileRef(grid, gridComp, local, out var tile) || tile.Tile.IsEmpty)
            return;

        direction = ToGridDirection(direction, current.EntityId, grid);

        var shod = _inventory.TryGetSlotEntity(wearer.Owner, "shoes", out var shoes);
        var sole = shoes ?? wearer.Owner;
        if (_puddles.TryGetPuddle(tile, out var puddle) && TryComp(puddle, out PuddleComponent? puddleComp) &&
            _solutions.TryGetSolution(puddle, puddleComp.SolutionName, out var solutionEntity, out var solution))
        {
            if (TryPickUpBlood(sole, shod, solutionEntity.Value, solution, now))
                return;

            if (solution.GetTotalPrototypeQuantity("SpaceCleaner") >= FixedPoint2.New(0.5f))
            {
                Clean(sole, 1f);
                return;
            }

            if (solution.GetTotalPrototypeQuantity("Water") >= 4 &&
                TryComp(sole, out WetBloodResidueComponent? washed))
            {
                washed.Amount *= 0.35f;
            }
        }

        if (!TryComp(sole, out WetBloodResidueComponent? blood) || blood.Amount < 0.075f || now >= blood.DryAt)
            return;

        var side = new Vector2(-direction.Y, direction.X) * (stride.Left ? 0.115f : -0.115f);
        var center = local.Position + side;
        var rotation = BloodMarkAngle(direction);
        var print = shod
            ? stride.Left ? "BloodTraceBootL" : "BloodTraceBootR"
            : stride.Left ? "BloodTraceBareL" : "BloodTraceBareR";
        AddMark(tile, local, center, rotation, print, stride.Left ? BloodMarkKind.LeftFoot : BloodMarkKind.RightFoot, blood.Color,
            Math.Clamp(0.12f + blood.Amount * 0.70f, 0f, 0.83f), now, 10);
        blood.Amount = MathF.Max(0f, blood.Amount * 0.87f - 0.036f);
    }

    private bool TryPickUpBlood(EntityUid sole, bool shod, Entity<SolutionComponent> solutionEntity, Solution solution, TimeSpan now)
    {
        ReagentQuantity strongest = default;
        foreach (var reagent in solution.Contents)
        {
            if (reagent.Quantity > strongest.Quantity && PoolBlood.Contains(reagent.Reagent.Prototype))
                strongest = reagent;
        }

        if (strongest.Quantity < FixedPoint2.New(0.45f) ||
            !_prototypes.TryIndex<ReagentPrototype>(strongest.Reagent.Prototype, out var prototype))
            return false;

        var concentration = (float) strongest.Quantity / (float) solution.Volume;
        var deposit = Math.Clamp((float) strongest.Quantity / 6f, 0.13f, 0.75f) * concentration;
        var residue = EnsureComp<WetBloodResidueComponent>(sole);
        var wet = residue.DryAt > now ? residue.Amount : 0f;
        residue.Color = wet > 0.05f
            ? Color.InterpolateBetween(residue.Color, prototype.SubstanceColor, deposit / (wet + deposit))
            : prototype.SubstanceColor;
        residue.Amount = MathF.Min(1f, wet + deposit);
        residue.DryAt = now + TimeSpan.FromSeconds(45);

        if (shod)
            Stain(sole, residue.Color, deposit * 0.32f, now, solution);
        _solutions.RemoveReagent(solutionEntity, strongest.Reagent, FixedPoint2.New(deposit * 0.27f));

        return true;
    }

    private void OnBloodLost(Entity<BloodstreamComponent> source, ref WoundBloodLostEvent args)
    {
        if (args.Blood.Volume <= FixedPoint2.New(0.08f))
            return;

        var now = _timing.CurTime;
        var volume = (float) args.Blood.Volume;
        var blood = args.Blood.GetColor(_prototypes);
        if (HasComp<HumanoidProfileComponent>(source))
        {
            AddWetWound(source.Owner, blood, volume, now);
            StainTorso(source.Owner, blood, Math.Clamp(volume * 0.056f, 0.026f, 0.31f), now, args.Blood);

            if (volume >= 2.5f && _inventory.TryGetSlotEntity(source.Owner, "gloves", out var gloves))
                Stain(gloves.Value, blood, MathF.Min(0.18f, volume * 0.026f), now, args.Blood);

            if (volume >= 3f && _inventory.TryGetSlotEntity(source.Owner, "shoes", out var shoes))
                Stain(shoes.Value, blood, MathF.Min(0.16f, volume * 0.021f), now, args.Blood);
        }

        if (_containers.IsEntityInContainer(source))
            return;

        var xform = Transform(source);
        var impact = TryGetImpactDirection(xform.Coordinates, args.ImpactOrigin, out var incoming);
        if (impact && volume >= 0.8f && args.ImpactOrigin is { } attacker)
            SpreadImpact(source.Owner, attacker, xform.Coordinates, incoming, blood, volume, now, args.Blood);

        if (xform.GridUid is not { } grid || !TryComp(grid, out MapGridComponent? gridComp) ||
            _gravity.IsWeightless(source.Owner))
            return;

        var local = _transform.WithEntityId(xform.Coordinates, grid);
        if (!_map.TryGetTileRef(grid, gridComp, local, out var tile) || tile.Tile.IsEmpty)
            return;

        var localDirection = (-_transform.GetWorldRotation(grid)).RotateVec(incoming);
        var offset = impact ? localDirection * 0.19f : new Vector2(_random.NextFloat(-0.13f, 0.13f), _random.NextFloat(-0.13f, 0.13f));
        var rotation = impact ? BloodMarkAngle(localDirection) : new Angle(_random.NextFloat(0f, MathF.Tau));
        var decal = impact ? "BloodTraceSplash" : _random.Pick(DropletMarks);
        AddMark(tile, local, local.Position + offset, rotation, decal, impact ? BloodMarkKind.Impact : BloodMarkKind.Droplet,
            blood, Math.Clamp(0.22f + volume * 0.075f, 0.25f, 0.95f), now, 16);
    }

    private void AddMark(TileRef tile, EntityCoordinates floor, Vector2 center, Angle rotation, string prototype, BloodMarkKind kind, Color color,
        float opacity, TimeSpan now, int minutes)
    {
        var key = (tile.GridUid, tile.GridIndices, kind);
        _marks.TryGetValue(key, out var old);
        if (old != null && !_decals.HasDecal(tile.GridUid, old.Id))
        {
            _marks.Remove(key);
            old = null;
        }

        if (old != null && now - old.Updated < TimeSpan.FromSeconds(6) && opacity < old.Tint.A + 0.18f)
            return;
        if (old == null && _marks.Count >= MaxMarks)
            return;

        EnsureComp<DecalGridComponent>(tile.GridUid);
        var tint = new Color(color.R, color.G, color.B, opacity);
        // Validate the supporting floor while keeping the rotated texture centered on the mark.
        var decal = new Decal(center - new Vector2(0.5f), prototype, tint, rotation, zIndex: 2, cleanable: true);
        if (!_decals.TryAddDecal(decal, floor, out var id))
            return;

        if (old != null)
            _decals.RemoveDecal(tile.GridUid, old.Id);

        _marks[key] = new FloorMark(id, now, now + TimeSpan.FromMinutes(minutes), tint);
    }

    private void Stain(EntityUid item, Color color, float amount, TimeSpan now, Solution sample)
    {
        var stain = EnsureComp<BloodStainComponent>(item);
        var original = stain.Coverage;
        stain.Color = original > 0f
            ? Color.InterpolateBetween(stain.Color, color, amount / (original + amount))
            : color;
        stain.Coverage = MathF.Min(1f, original + amount * (1f - original * 0.55f));
        stain.Dried = false;
        var timer = EnsureComp<BloodStainDryingComponent>(item);
        timer.DryAt = now + TimeSpan.FromSeconds(50);
        timer.LastFade = timer.DryAt;
        Dirty(item, stain);

        TryComp(item, out BloodStainEvidenceComponent? evidence);
        if (evidence?.Donors.Count >= MaxStainDonors)
            return;

        foreach (var reagent in sample.Contents)
        {
            if (reagent.Reagent.Data == null)
                continue;

            foreach (var data in reagent.Reagent.Data)
            {
                if (data is not DnaData { DNA.Length: > 0 } donor)
                    continue;

                evidence ??= EnsureComp<BloodStainEvidenceComponent>(item);
                evidence.Donors.Add(donor.DNA);
                if (evidence.Donors.Count >= MaxStainDonors)
                    return;
            }
        }
    }

    public bool HasStain(EntityUid item)
    {
        return TryComp<BloodStainComponent>(item, out var stain) && stain.Coverage > 0f;
    }

    public void Clean(EntityUid item, float amount = 1f)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        if (amount <= 0f)
            return;

        if (TryComp(item, out WetBloodResidueComponent? residue))
            residue.Amount *= 1f - amount;

        if (TryComp(item, out BloodStainComponent? stain) && stain.Coverage > 0f)
        {
            ReduceStain(item, stain, amount);
            if (stain.Coverage == 0f)
                RemComp<BloodStainDryingComponent>(item);
        }
    }

    private void ReduceStain(EntityUid uid, BloodStainComponent stain, float amount)
    {
        stain.Coverage = MathF.Max(0f, stain.Coverage - amount);
        if (stain.Coverage == 0f)
        {
            stain.Dried = false;
            RemComp<BloodStainEvidenceComponent>(uid);
        }
        Dirty(uid, stain);
    }

    public override void Update(float frameTime)
    {
        var now = _timing.CurTime;
        if (now < _nextMaintenance)
            return;

        _nextMaintenance = now + TimeSpan.FromSeconds(4);
        var drying = EntityQueryEnumerator<BloodStainDryingComponent, BloodStainComponent>();
        while (drying.MoveNext(out var uid, out var timer, out var stain))
        {
            if (now < timer.DryAt)
                continue;

            if (!stain.Dried)
            {
                stain.Dried = true;
                Dirty(uid, stain);
            }

            var elapsed = now - timer.LastFade;
            if (elapsed < TimeSpan.FromSeconds(12))
                continue;

            timer.LastFade = now;
            ReduceStain(uid, stain, (float) elapsed.TotalSeconds / 360f);
            if (stain.Coverage == 0f)
                RemCompDeferred<BloodStainDryingComponent>(uid);
        }

        _expiredMarks.Clear();
        foreach (var (key, mark) in _marks)
        {
            if (TerminatingOrDeleted(key.Grid) || !_decals.HasDecal(key.Grid, mark.Id))
            {
                _expiredMarks.Add(key);
                continue;
            }

            if (now >= mark.Expires)
            {
                _decals.RemoveDecal(key.Grid, mark.Id);
                _expiredMarks.Add(key);
                continue;
            }

            if (mark.Dried || now - mark.Updated < TimeSpan.FromSeconds(48))
                continue;

            var tint = mark.Tint;
            var dry = new Color(tint.R * 0.7f, tint.G * 0.68f, tint.B * 0.64f, tint.A * 0.8f);
            mark.Dried = true;
            if (!_decals.SetDecalColor(key.Grid, mark.Id, dry))
                _expiredMarks.Add(key);
        }

        foreach (var key in _expiredMarks)
            _marks.Remove(key);
    }
}

