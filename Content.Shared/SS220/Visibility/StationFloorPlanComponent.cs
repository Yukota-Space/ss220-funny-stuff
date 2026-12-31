// c SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Robust.Shared.GameStates;

namespace Content.Shared.SS220.Visibility;

/// <summary>Authored station flooring at map load. Never contains decals, fixtures or actors.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class StationFloorPlanComponent : Component
{
    public const int MaxCells = 128 * 1024;

    [AutoNetworkedField] public Vector2i Origin;
    [AutoNetworkedField] public Vector2i Size;
    [AutoNetworkedField] public string[] Materials = [];
    [AutoNetworkedField] public byte[] Cells = [];
}
