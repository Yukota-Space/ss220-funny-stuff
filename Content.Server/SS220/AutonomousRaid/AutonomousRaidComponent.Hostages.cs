// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaidComponent
{
    [ViewVariables] public RaidHostageStatus HostageStatus;
    [ViewVariables] public RaidHostageResolution HostageResolution;
    [ViewVariables] public RaidHostageResolution HostageLastResolution;
    [ViewVariables] public int HostageAttemptCount;
    [ViewVariables] public int HostagePlayerAttemptCount;
    [ViewVariables] public int HostagePlayerCuffStarts;
    [ViewVariables] public int HostagePlayerCapturedCount;
    [ViewVariables] public int HostageCapturedCount;
    [ViewVariables] public int HostagePreservedCount;
    [ViewVariables] public int HostageLostCount;
    [ViewVariables] public int HostageAttackSelectedCount;
    [ViewVariables] public EntityUid? HostageCaptive;
    [ViewVariables] public EntityUid? HostageCustodian;
    [ViewVariables] public EntityUid? HostageCuffs;
    public EntityUid? HostageLastCaptive;
    public TimeSpan HostageLastTargetRetry;
    public EntityUid? HostageGraceTarget;
    public TimeSpan HostageGraceUntil;
    public EntityUid? HostageResumeTarget;
    public TimeSpan HostageResumeUntil;
    public TimeSpan HostageDeadline;
    public TimeSpan HostagePullDeadline;
    public TimeSpan HostageRetryAfter;
    public bool HostagePullEstablished;
    internal RaidCaptiveLine? LastCaptivePrompt;
}

public enum RaidHostageStatus : byte
{
    None,
    Apprehending,
    Holding,
    Releasing,
}

public enum RaidHostageResolution : byte
{
    None,
    Preserve,
    Attack,
    Lost,
}
