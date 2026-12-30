// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Robust.Shared.GameStates;

namespace Content.Shared.SS220.Blood;

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(true)]
public sealed partial class BloodStainComponent : Component
{
    [AutoNetworkedField] public Color Color;
    [AutoNetworkedField] public float Coverage;
    [AutoNetworkedField] public bool Dried;
}

