// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;

namespace Content.Server.SS220.Blood;

[RegisterComponent]
public sealed partial class BloodTrackStrideComponent : Component
{
    public float Distance;
    public Vector2 Direction;
    public bool Left;
    public TimeSpan NextStep;
}

[RegisterComponent]
public sealed partial class WetBloodResidueComponent : Component
{
    public float Amount;
    public Color Color;
    public TimeSpan DryAt;
}

[RegisterComponent]
public sealed partial class WetWoundBloodComponent : Component
{
    public float Amount;
    public Color Color;
    public float DragDistance;
    public TimeSpan DryAt;
}

[RegisterComponent]
public sealed partial class BloodStainEvidenceComponent : Component
{
    [ViewVariables] public readonly HashSet<string> Donors = new();
}

[RegisterComponent]
public sealed partial class BloodStainDryingComponent : Component
{
    public TimeSpan DryAt;
    public TimeSpan LastFade;
}

