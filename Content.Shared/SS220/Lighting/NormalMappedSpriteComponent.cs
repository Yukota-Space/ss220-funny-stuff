// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

namespace Content.Shared.SS220.Lighting;

[RegisterComponent]
public sealed partial class NormalMappedSpriteComponent : Component
{
    [DataField(required: true)]
    public string[] Layers = [];

    [DataField]
    public bool NormalRsi;
}
