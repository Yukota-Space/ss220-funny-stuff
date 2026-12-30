// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaiderComponent
{
    internal EntityUid? HostageKit;
    internal TimeSpan HostageKitRetryAfter;
}
