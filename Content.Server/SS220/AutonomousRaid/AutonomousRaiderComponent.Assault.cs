// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

namespace Content.Server.SS220.AutonomousRaid;

public sealed partial class AutonomousRaiderComponent
{
    public EntityUid? AssaultAttackTarget;
    public int AssaultIneffectiveHits;
    public TimeSpan LastBloodlineAttempt;
    public float LastBloodlineTargetDamage;
    public EntityUid? BloodlineRangedTarget;
    public TimeSpan BloodlineRangedHoldUntil;
    public TimeSpan AssaultActionProgressAt;
    public EntityUid? AssaultCheckedContact;
    public TimeSpan AssaultCheckedAt;
}
