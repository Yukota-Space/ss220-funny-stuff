// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Robust.Shared.Serialization;

namespace Content.Shared.SS220.Discord;

/// <summary>
/// Compatibility DTO for staff assignments from the existing Discord integration.
/// </summary>
[Serializable, NetSerializable]
public sealed class DiscordSponsorInfo
{
    /// <summary>
    /// Wire name retained for compatibility; only verified staff roles are forwarded to clients.
    /// </summary>
    public SponsorTier[] Tiers { get; set; } = Array.Empty<SponsorTier>();

    public static bool IsStaffRole(SponsorTier role)
    {
        return role is SponsorTier.Developer or SponsorTier.Spriter or SponsorTier.QA or SponsorTier.Mapper
            or SponsorTier.WikiEdit or SponsorTier.LoreEdit or SponsorTier.Moderator or SponsorTier.Administrator
            or SponsorTier.Mentor or SponsorTier.SeniorDevTeam or SponsorTier.HeadDeveloper;
    }
}
