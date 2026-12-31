// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.SS220.AutonomousRaid;

namespace Content.Server.SS220.AutonomousRaid;

[RegisterComponent]
public sealed partial class RaidDebugSpawnerComponent : Component
{
    [DataField(required: true)]
    public RaidRole Role;

    [DataField]
    public float Difficulty = .5f;
}
