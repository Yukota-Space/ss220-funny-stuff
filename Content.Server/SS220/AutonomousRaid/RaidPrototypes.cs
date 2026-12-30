// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Objectives;
using Content.Shared.Roles;
using Content.Shared.SS220.AutonomousRaid;
using Robust.Shared.Prototypes;

namespace Content.Server.SS220.AutonomousRaid;

[Prototype]
public sealed partial class RaidMissionPrototype : IPrototype
{
    [IdDataField] public string ID { get; private set; } = default!;
    [DataField(required: true)] public RaidMission Kind;
    [DataField(required: true)] public LocId Briefing;
    [DataField] public float MinimumDifficulty;
    [DataField] public float Weight = 1f;
    [DataField] public TimeSpan Duration = TimeSpan.FromMinutes(9);
    [DataField] public TimeSpan BloodlineDuration = TimeSpan.FromSeconds(140);
    [DataField] public ProtoId<StealTargetGroupPrototype>? TheftGroup;
    [DataField] public int SabotageCount = 2;
    [DataField] public LocId? Landmark;
}

public enum RaidMission : byte
{
    Theft,
    Sabotage,
    Nuclear,
    Assault,
    Bloodline,
}

[Prototype]
public sealed partial class RaidLoadoutPrototype : IPrototype
{
    [IdDataField] public string ID { get; private set; } = default!;
    [DataField(required: true)] public ProtoId<StartingGearPrototype> Gear;
    [DataField] public float MinimumDifficulty;
    [DataField] public RaidRole? Role;
}

[Prototype]
public sealed partial class RaidArmamentPrototype : IPrototype
{
    [IdDataField] public string ID { get; private set; } = default!;
    [DataField(required: true)] public EntProtoId Weapon;
    [DataField(required: true)] public EntProtoId Magazine;
    [DataField] public float MinimumDifficulty;
    [DataField] public int SpareMagazines = 2;
}

[Prototype]
public sealed partial class RaidConversationPrototype : IPrototype
{
    [IdDataField] public string ID { get; private set; } = default!;
    [DataField(required: true)] public RaidScene Scene;
    [DataField] public float TrustChange = .05f;
    [DataField(required: true)] public List<RaidDialoguePart> Participants = new();
    [DataField(required: true)] public List<RaidDialogueTurn> Turns = new();
}

[DataDefinition]
public sealed partial class RaidDialoguePart
{
    [DataField] public RaidRole? Role;
    [DataField] public bool? Veteran;
    [DataField] public float MinDamage;
}

[DataDefinition]
public sealed partial class RaidDialogueTurn
{
    [DataField] public int Speaker;
    [DataField(required: true)] public List<LocId> Lines = new();
}

public enum RaidScene : byte
{
    Briefing,
    Quiet,
    Treatment,
    Critical,
    Casualty,
    Extraction,
    Debrief,
}

public enum RaidCue : byte
{
    Briefing,
    Radio,
    Contact,
    LostContact,
    Moving,
    Docked,
    Blocked,
    Equipment,
    Wounded,
    Bleeding,
    Breathing,
    Critical,
    Treating,
    Stabilized,
    Supplies,
    Retreat,
    Surrender,
    Fear,
    Frustration,
    Assured,
    Loss,
    Boarding,
    FoundObjective,
    MissionSuccess,
    MissionFailure,
    Thanks,
    ReplyStatus,
    ReplyIdentity,
    ReplyWait,
    ReplyHelp,
    ReplyMission,
    ReplyGreeting,
    ReplyUnknown,
    RescueStarted,
    RescueDelivered,
}
