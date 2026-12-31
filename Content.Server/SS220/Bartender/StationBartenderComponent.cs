// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.FixedPoint;
using Robust.Shared.Map;

namespace Content.Server.SS220.Bartender;

[RegisterComponent]
public sealed partial class StationBartenderComponent : Component
{
    [DataField] public EntityCoordinates? Home;
    [DataField] public float BarRadius = 7f;
    [DataField] public EntityUid? Glass;
    [DataField] public EntityUid? Mixer;
    public bool ShakeStarted;
    [DataField] public TimeSpan ReturnInterval = TimeSpan.FromMinutes(3);

    public readonly Queue<(EntityUid Customer, string Drink)> Orders = new();
    public readonly List<(EntityUid Machine, EntityUid Bottle, string Reagent, FixedPoint2 Amount)> Pours = new();
    public readonly HashSet<EntityUid> Nearby = new();
    public EntityUid? Customer;
    public EntityUid? Counter;
    public string? Drink;
    public FixedPoint2 Expected;
    public int PourIndex;
    public TimeSpan NextWork;
    public TimeSpan Deadline;
    public TimeSpan NextSpeech;
    public TimeSpan? VendDeadline;
    public EntityUid? ApproachTarget;
    public int ApproachIndex;
    public TimeSpan NextApproach;
    public TimeSpan NextReturnRetry;
}

[RegisterComponent]
public sealed partial class BarRegularComponent : Component
{
    [DataField] public Dictionary<EntityUid, BarVisit> Visits = new();
    public TimeSpan NextCheck;
    public TimeSpan NextOrder;
}

[DataDefinition]
public sealed partial class BarVisit
{
    [DataField] public string LastDrink = string.Empty;
    public TimeSpan? AwaySince;
    public TimeSpan LastServed;
}
