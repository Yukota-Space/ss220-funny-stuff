// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

namespace Content.Server.SS220.AutonomousRaid;

[RegisterComponent]
public sealed partial class AutonomousRaidCaptiveComponent : Component
{
    [ViewVariables] public EntityUid Raid;
    [ViewVariables] public EntityUid Custodian;
    [ViewVariables] public EntityUid Restraints;

    internal RaidCaptiveLine Prompt;
    internal RaidCaptiveLine? PendingLine;
    internal RaidCaptiveLine? LastReply;
    internal TimeSpan SpeakAfter;
    internal bool PromptSpoken;
    internal int ReplyCount;
}
