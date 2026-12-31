// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Shared.Preferences;
using Content.Shared.SS220.AutonomousRaid;
using Content.Shared.SS220.TTS;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Server.SS220.AutonomousRaid;

[RegisterComponent]
public sealed partial class AutonomousRaiderComponent : Component
{
    [ViewVariables] public EntityUid Raid;
    internal HumanoidCharacterProfile? VoiceProfile;
    internal TtsVoice? AssignedVoice;
    [ViewVariables] public EntityUid? IssuedWeapon;
    public readonly List<EntityUid> IssuedMagazines = new();
    [ViewVariables] public int RecoveryCount;
    [ViewVariables] public int ShotsAccepted;
    [ViewVariables] public RaidRole Role;
    [ViewVariables] public float CombatSkill;
    [ViewVariables] public float MedicalSkill;
    [ViewVariables] public float TechnicalSkill;
    [ViewVariables] public float Courage;
    [ViewVariables] public float Caution;
    [ViewVariables] public float Sociability;
    [ViewVariables] public float Discipline;
    [ViewVariables] public float Aggression;
    [ViewVariables] public float Composure;
    [ViewVariables] public float Stress;
    [ViewVariables] public bool Veteran;
    [ViewVariables] public bool Surrendered;
    [ViewVariables] public LocId Past;
    [ViewVariables] public LocId Motive;
    [ViewVariables] public LocId Future;

    public TimeSpan NextDecision;
    public TimeSpan NextAction;
    public TimeSpan NextProgressCheck;
    public TimeSpan NextSpeech;
    public TimeSpan NextReply;
    public EntityUid? SpeechAddress;
    public RaidCue? Reply;
    public bool ReplyRadio;
    public TimeSpan ReplyExpires;
    public TimeSpan CueExpires;
    public TimeSpan NextEmote;
    public TimeSpan PauseForConversationUntil;
    public EntityUid? Transmitting;
    public EntityCoordinates TransmissionPosition;
    internal readonly Dictionary<RaidCue, (EntityUid? Subject, TimeSpan LastSignal, TimeSpan NextAllowed)> SpeechHistory = new();
    internal EntityUid? ReportedContact;
    internal TimeSpan ContactReportedAt;
    internal EntityUid? LastReplyCaller;
    internal RaidCue? LastReplyTopic;
    internal TimeSpan LastReplyAt;
    public LocId LastLine;
    public RaidCue? PendingCue;
    public EntityUid? CueSubject;
    public RaidIntent Intent;
    public EntityUid? Target;
    public EntityUid? Tool;
    internal EntityUid? CorpseLootItem;
    internal EntityUid? CorpseLootPack;
    internal TimeSpan CorpseLootUntil;
    public EntityCoordinates? Destination;
    public EntityCoordinates? LastProgress;
    public EntityCoordinates? PreviousWaypoint;
    public EntityCoordinates? FallbackWaypoint;
    public TimeSpan FallbackUntil;
    public TimeSpan NextApproachCheck;
    public TimeSpan RetryMovementAt;
    public EntityCoordinates? RouteGoal;
    public EntityUid? ApproachTarget;
    public EntityCoordinates? ApproachAnchor;
    public EntityCoordinates? ApproachWaypoint;
    public int TriedApproaches;
    public EntityCoordinates? LastSafePosition;
    public EntityCoordinates StagingPosition;
    public EntityUid? FailedTarget;
    public TimeSpan RetryTargetAfter;
    public TimeSpan ThreatUntil;
    public TimeSpan RetreatUntil;
    public TimeSpan CombatReactionUntil;
    public TimeSpan NextGrenade;
    public TimeSpan NextEquipmentCheck;
    public TimeSpan NextStandAttempt;
    public bool RecoveringFromFall;
    public TimeSpan NextDoorSurvey;
    internal EntityUid? DoorPryTarget;
    internal Content.Shared.DoAfter.DoAfterId? DoorPryAction;
    internal EntityUid? DoorBreakTarget;
    internal TimeSpan DoorBreakDeadline;
    internal TimeSpan DoorBreakTouch;
    internal TimeSpan DoorBreakProgress;
    internal float DoorBreakDamage;
    internal EntityCoordinates? EscortAnchor;
    internal EntityCoordinates? EscortGoal;
    public IReadOnlyDictionary<(EntityUid Grid, Vector2i Tile), float>? RaidDoorCosts;
    public readonly Dictionary<EntityUid, (EntityCoordinates Position, float Cost, TimeSpan Expires)> KnownDoors = new();
    public readonly Dictionary<EntityUid, TimeSpan> DoorCooldowns = new();
    public readonly Dictionary<EntityUid, (int Count, TimeSpan Expires)> DoorAttempts = new();
    public EntityUid? Hostile;
    public EntityUid? LastAggressor;
    public EntityCoordinates? HeardGunshot;
    public TimeSpan HeardGunshotUntil;
    public TimeSpan NextHearingCheck;
    public EntityCoordinates? FirePosition;
    public EntityUid? FirePositionTarget;
    internal readonly List<(EntityUid Gun, TimeSpan Until)> DeferredCombatGuns = new(2);
    public TimeSpan FirePositionUntil;
    public TimeSpan NextFirePositionSearch;
    [ViewVariables] public EntityUid? ReloadWeapon;
    [ViewVariables] public EntityCoordinates? ReloadCover;
    public int ReloadMinimumRounds;
    public TimeSpan ReloadMoveUntil;
    public TimeSpan ReloadUntil;
    public TimeSpan NextReloadSurvey;
    public EntityCoordinates? LastHostilePosition;
    public TimeSpan LastHostileAt;
    public Vector2 ContactHeading;
    [ViewVariables] public EntityCoordinates? ContactSearchPoint;
    [ViewVariables] public int ContactSearchChecks;
    public EntityCoordinates? ExploreTarget;
    public TimeSpan ExploreUntil;
    public int FailedMoves;
    public int LostCount;
    public bool HasBoarded;
    public bool NeedsAir;
    public bool NeedsTreatment;
    public bool NeedsResupply;
    public bool WasLowOnAir;
    public bool PerformingEva;
    public EntityUid? EvaDestinationGrid;
    public EntityUid? EvaSourceGrid;
    public EntityUid? EvaEntryDoor;
    public EntityUid? EvaExitDoor;
    public bool EvaAtEntryApproach;
    public EntityCoordinates? EvaDetour;
    public EntityCoordinates? EvaPreviousDetour;
    public TimeSpan NextEvaDoorSearch;
    public TimeSpan NextEvaExitSearch;
    public TimeSpan NextEvaPathCheck;
    public EntityCoordinates? EvaSegmentTarget;
    public TimeSpan NextWatchdogSample;
    public TimeSpan WatchdogMovementAt;
    public TimeSpan WatchdogGoalProgressAt;
    public TimeSpan NextWatchdogRetry;
    public TimeSpan WatchdogDetourUntil;
    public TimeSpan NextWatchdogWake;
    public EntityCoordinates? WatchdogPosition;
    public EntityCoordinates? WatchdogGoal;
    public EntityCoordinates? WatchdogDetour;
    internal EntityUid? WatchdogPursuitTarget;
    internal bool WatchdogManualStep;
    internal TimeSpan NextEvaSuitCheck;
    public float WatchdogBestDistance;
    public int WatchdogPathCount;
    public int WatchdogAttempts;
    [ViewVariables] public int WatchdogRecoveries;
    public TimeSpan NextEvaProgress;
    public EntityCoordinates? EvaProgressPosition;
    public Vector2? EvaProgressTarget;
    public int EvaStalls;
    public TimeSpan RouteBlockedUntil;
    public readonly Dictionary<EntityCoordinates, TimeSpan> BlockedWaypoints = new();

    public readonly Dictionary<EntityUid, (EntityCoordinates Position, TimeSpan SeenAt)> Observations = new();
    public readonly Dictionary<EntityCoordinates, TimeSpan> Visited = new();
    public readonly Dictionary<EntityUid, float> Trust = new();
    public readonly HashSet<ProtoId<RaidConversationPrototype>> Discussed = new();
    public readonly HashSet<EntityUid> ReportedCasualties = new();
    public readonly HashSet<EntityUid> KnownItems = new();
    public readonly HashSet<EntityUid> Nearby = new();
    public readonly List<EntityUid> Inventory = new();
    public readonly List<EntityUid> VisibleHostiles = new();
}

public enum RaidIntent : byte
{
    Hold,
    Fight,
    Treat,
    Rescue,
    Use,
    Loot,
    Repair,
    Move,
    Pilot,
    Surrender,
    Captive,
}
