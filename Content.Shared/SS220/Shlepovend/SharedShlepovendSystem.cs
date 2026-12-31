// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Roles;
using Content.Shared.SS220.Discord;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared.SS220.Shlepovend;

public abstract partial class SharedShlepovendSystem : EntitySystem
{
    public const int RoundTokens = 5;

    public static bool CanUseGroup(ShlepaRewardGroupPrototype group, SponsorTier[] staffRoles)
    {
        if (group.RequiredRole is { } required)
            return DiscordSponsorInfo.IsStaffRole(required) && Array.IndexOf(staffRoles, required) >= 0;

        return group.PublicCatalog;
    }

    /// <summary>
    /// Checks whether the player's job meets the reward's job restriction, if one is configured.
    /// </summary>
    public static bool IsJobAllowed(ShlepaRewardGroupPrototype group, EntProtoId item, ProtoId<JobPrototype>? job)
    {
        return !group.RequiredJobs.TryGetValue(item, out var jobs)
            || job is { } id && jobs.Contains(id);
    }
}

[Serializable, NetSerializable]
public sealed class ShlepovendStateMsg : EntityEventArgs
{
    public int Tokens;
    public ProtoId<JobPrototype>? Job;
}

[Serializable, NetSerializable]
public sealed class ShlepovendPurchaseMsg : BoundUserInterfaceMessage
{
    public ProtoId<ShlepaRewardGroupPrototype> GroupId;
    public EntProtoId ItemId;
}
