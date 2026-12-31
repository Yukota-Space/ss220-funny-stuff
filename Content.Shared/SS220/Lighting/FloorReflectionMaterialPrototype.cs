// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using Content.Shared.Maps;
using Robust.Shared.Prototypes;

namespace Content.Shared.SS220.Lighting;

[Prototype]
public sealed partial class FloorReflectionMaterialPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = string.Empty;

    [DataField(required: true)]
    public float Reflectivity;

    [DataField(required: true)]
    public List<ProtoId<ContentTileDefinition>> Tiles = new();
}
