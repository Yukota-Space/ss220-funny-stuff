// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Threading;
using System.Threading.Tasks;
using Content.Server.NPC.Pathfinding;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Server.SS220.AutonomousRaid;

[RegisterComponent]
public sealed partial class AutonomousRaidComponent : Component
{
    [ViewVariables] public readonly List<EntityUid> Members = new();
    [ViewVariables] public EntityUid Station;
    [ViewVariables] public EntityUid StationGrid;
    [ViewVariables] public EntityUid Shuttle;
    [ViewVariables] public EntityUid Console;
    [ViewVariables] public EntityUid? Leader;
    [ViewVariables] public EntityUid? Pilot;
    [ViewVariables] public EntityUid? MissionActor;
    [ViewVariables] public EntityUid? Bomb;
    [ViewVariables] public EntityUid? LastLoss;
    [ViewVariables] public float Difficulty;
    [ViewVariables] public RaidPhase Phase;
    [ViewVariables] public RaidMissionPrototype Mission = default!;
    [ViewVariables] public bool ObjectiveAchieved;
    [ViewVariables] public int SabotagedCount;
    [ViewVariables] public int Casualties;

    public string? BombCode;
    public EntityUid? Payload;
    [ViewVariables] public EntityUid? NuclearDisk;
    [ViewVariables] public bool NuclearDetonated;
    [ViewVariables] public EntityUid? NuclearAccessTarget;
    [ViewVariables] public EntityUid? NuclearAccessItem;
    [ViewVariables] public EntityCoordinates? NuclearAccessPosition;
    [ViewVariables] public TimeSpan NuclearActorProgressAt;
    internal TimeSpan NextNuclearPlantSearch;
    [ViewVariables] public float NuclearActorDistance;
    internal EntityUid? NuclearLeaseActor;
    internal EntityCoordinates? NuclearActorPosition;
    internal EntityCoordinates? NuclearPathGoal;
    internal int NuclearPathRemaining;
    internal readonly Dictionary<EntityUid, TimeSpan> NuclearActorRetryUntil = new();
    public EntityUid? ShipAirlock;
    public EntityUid? StationAirlock;
    public EntityCoordinates? Rendezvous;
    public EntityCoordinates? StationRendezvous;
    public EntityCoordinates? SafeHarbor;
    public EntityCoordinates? SabotageSite;
    public EntityCoordinates? SupplyPosition;
    public EntityCoordinates? BombStowPosition;
    public EntityCoordinates? SearchArea;
    public TimeSpan NextRouteCheck;
    internal RaidBoardingProbe? BoardingProbe;
    public readonly Dictionary<EntityUid, TimeSpan> RejectedDockUntil = new();
    public readonly List<EntityCoordinates> StationArrivalPoints = new();
    public readonly List<EntityCoordinates> ShipArrivalPoints = new();
    public int RoutePortal = -1;
    public int RouteProgressCount;
    public TimeSpan RouteProgressAt;
    public TimeSpan? ArmedAt;
    public bool ArrivedHome;
    public TimeSpan ConversationExpires;
    public TimeSpan PhaseUntil;
    public TimeSpan NextUpdate;
    public TimeSpan NextDialogue;
    public TimeSpan NextRadio;
    internal TimeSpan NextRoutineCall;
    internal TimeSpan NextLocalCall;
    internal RaidPhase ConversationPhase;
    internal RaidPhase? LastIdleConversationPhase;
    internal EntityUid? ConversationLoss;
    internal EntityUid? ReplyCaller;
    internal EntityUid? ReplyNominee;
    internal TimeSpan ReplyEventAt;
    internal RaidCue ReplyEventTopic;
    internal int ReplyRank;
    internal float ReplyDistance;
    internal readonly List<RaidConversationPrototype> DialogueOptions = new();
    internal readonly (RaidCue Cue, EntityUid? Topic, EntityCoordinates Origin, bool Radio, TimeSpan Until)[] RecentCalls =
        new (RaidCue, EntityUid?, EntityCoordinates, bool, TimeSpan)[24];
    internal int NextCallSlot;
    public bool Halted;

    public RaidConversationPrototype? Conversation;
    public int DialogueTurn;
    public readonly List<EntityUid> Speakers = new();
    public readonly HashSet<ProtoId<RaidConversationPrototype>> UsedConversations = new();
    public readonly HashSet<EntityUid> DisabledEquipment = new();
    public readonly Dictionary<EntityUid, (EntityCoordinates Position, TimeSpan SeenAt)> Reports = new();
}

internal sealed record RaidBoardingProbe(EntityUid ShipDoor, EntityUid StationDoor, int Portal,
    EntityCoordinates ShipPoint, EntityCoordinates StationPoint, EntityUid DestinationGrid,
    Task<PathResultEvent> Path, CancellationTokenSource Cancel, TimeSpan Expires);

public enum RaidPhase : byte
{
    Briefing,
    Inbound,
    Active,
    Extracting,
    Outbound,
    Finished,
}
