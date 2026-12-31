// c SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Shared.SS220.Lighting;

[Prototype]
public sealed partial class SpriteNormalAtlasPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = string.Empty;

    [DataField(required: true)]
    public ResPath Texture { get; private set; }

    [DataField(required: true)]
    public Dictionary<string, Dictionary<string, int>> States { get; private set; } = new();
}
