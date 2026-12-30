// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Robust.Shared.Map;

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaiderComponent
{
    [ViewVariables] public EntityUid? CasualtyRescuer;
    [ViewVariables] public EntityUid? CasualtyPatient;
    [ViewVariables] public EntityCoordinates? CasualtyDropoff;
    internal EntityCoordinates? CasualtyShelter;
    internal EntityUid? CasualtyRetryPatient;
    internal EntityUid? CasualtyShuttle;
    internal TimeSpan CasualtyRetryAt;
    internal TimeSpan CasualtyDeadline;
    internal TimeSpan CasualtyProgressBy;
    internal TimeSpan NextCasualtyStep;
    internal TimeSpan NextCasualtySafetyCheck;
    internal float CasualtyBestDistance;
    internal RaidPhase CasualtyPhase;
    internal bool CasualtyPullStarted;
}
