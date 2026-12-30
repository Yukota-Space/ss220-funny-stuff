// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Robust.Shared.Map;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaiderComponent
{
    public TimeSpan NextAccessSearch;
    public TimeSpan AccessPlanUntil;
    public TimeSpan AccessRetryAfter;
    public EntityUid? AccessConsole;
    public EntityUid? AccessTargetCard;
    public EntityUid? AccessDonorCard;
    public EntityCoordinates? AccessConsolePosition;
    public EntityCoordinates? AccessTargetPosition;
    public EntityCoordinates? AccessDonorPosition;
    public bool AccessDirectPickup;
    public bool AccessInsertedTarget;
    public bool AccessInsertedDonor;
    public bool AccessCleaningUp;
    public bool AccessProgrammed;
    [ViewVariables] public int AccessImprovements;
}
