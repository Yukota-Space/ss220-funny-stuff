// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidComponent
{
    [ViewVariables] public int AssaultRemainingOpponents;
    [ViewVariables] public int AssaultPeakOpponents;

    public TimeSpan NextAssaultCheck;
    public readonly Dictionary<EntityUid, float> AssaultDamageBaseline = new();
}
