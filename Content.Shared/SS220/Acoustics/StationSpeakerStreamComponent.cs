// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Robust.Shared.GameStates;
using Robust.Shared.Player;

namespace Content.Shared.SS220.Acoustics;

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class StationSpeakerStreamComponent : Component
{
    public const float AudibleRadius = 32f;

    [AutoNetworkedField]
    public bool Extended;

    public EntityUid Emitter;
    public HashSet<ICommonSession>? Subscribers;
}
