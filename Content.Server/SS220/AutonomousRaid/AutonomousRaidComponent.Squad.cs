// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidComponent
{
    public readonly Dictionary<(EntityUid Grid, int X, int Y), TimeSpan> SearchCoverage = new();
}
