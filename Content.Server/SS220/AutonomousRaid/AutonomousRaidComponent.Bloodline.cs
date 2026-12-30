// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Robust.Shared.Map;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidComponent
{
    [ViewVariables] public TimeSpan BloodlineDuration = TimeSpan.FromSeconds(140);
    [ViewVariables] public TimeSpan? BloodlineEndsAt;
    [ViewVariables] public bool BloodlineWindowComplete;
    [ViewVariables] public float BloodlinePoints;
    [ViewVariables] public long BloodlineDamagedObjects;
    [ViewVariables] public BloodlineRescueState BloodlineRescueStatus;
    [ViewVariables] public EntityUid? BloodlineRescueShuttle;
    [ViewVariables] public EntityUid? BloodlineRescueConsole;
    [ViewVariables] public EntityUid? BloodlineRescueHome;
    [ViewVariables] public EntityUid? BloodlineOriginalShuttle;
    internal EntityCoordinates? BloodlineRescueHarbor;
    internal EntityCoordinates? BloodlineOriginalHarbor;
    internal EntityUid? BloodlineOriginalConsole;
    internal bool BloodlineWindowClosed;
    internal int BloodlineOutboundFailures;
    internal TimeSpan BloodlineRescueDeadline;
    internal TimeSpan NextBloodlineRescueCheck;
    internal EntityUid? BloodlineTrackingOwner;
    internal readonly HashSet<EntityUid> BloodlineTrackedTargets = new();
    internal readonly List<EntityCoordinates> BloodlineRescueStaging = new();
}

[RegisterComponent]
public sealed partial class BloodlineTargetComponent : Component
{
    public readonly Dictionary<EntityUid, bool> Raids = new();
}

public enum BloodlineRescueState : byte
{
    None,
    Staged,
    Inbound,
    Arrived,
    Fallback,
    Returning,
    Cleaned,
}
