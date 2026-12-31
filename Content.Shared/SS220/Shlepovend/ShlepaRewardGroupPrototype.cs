// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Roles;
using Content.Shared.SS220.Discord;
using Robust.Shared.Prototypes;

namespace Content.Shared.SS220.Shlepovend;

/// <summary>
/// Defines a group of Shlepovend rewards and their access requirements.
/// </summary>
[Prototype("ShlepaRewardGroup")]
public sealed partial class ShlepaRewardGroupPrototype : IPrototype
{
    [ViewVariables]
    [IdDataField]
    public string ID { get; private set; } = default!;

    [ViewVariables(VVAccess.ReadOnly), DataField]
    public bool PublicCatalog = false;

    [ViewVariables(VVAccess.ReadOnly), DataField]
    public Dictionary<EntProtoId, int> Rewards = new();

    /// <summary>
    /// Lists the allowed jobs for each restricted reward. Rewards without an entry are available to any job.
    /// </summary>
    [DataField]
    public Dictionary<EntProtoId, HashSet<ProtoId<JobPrototype>>> RequiredJobs = [];

    [ViewVariables(VVAccess.ReadOnly), DataField]
    public SponsorTier? RequiredRole = null;

    [ViewVariables(VVAccess.ReadOnly), DataField]
    public string Name = "";

    /// <summary>
    /// Is this group hidden from shlepovend when the requirement is not met.
    /// </summary>
    [ViewVariables(VVAccess.ReadOnly), DataField]
    public bool IsHiddenOnInsufficient = false;
}
