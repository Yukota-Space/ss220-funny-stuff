// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidComponent
{
    [ViewVariables] public int FlightSeatCapacity;
    [ViewVariables] public int FlightSeatsReserved;
    [ViewVariables] public int FlightSeated;
    internal bool FlightSeatPlanActive;
    internal TimeSpan NextFlightSeatPlan;
    internal TimeSpan? FlightSeatDeadline;
}

public sealed partial class AutonomousRaiderComponent
{
    [ViewVariables] public EntityUid? FlightSeat;
    [ViewVariables] public EntityUid? FlightSecuredSeat;
    internal bool FlightSeatExamined;
    internal float FlightSeatDistance;
    internal TimeSpan FlightSeatProgressAt;
    internal TimeSpan NextFlightBuckleAttempt;
    internal readonly Dictionary<EntityUid, TimeSpan> FlightSeatRetryUntil = new();
}
