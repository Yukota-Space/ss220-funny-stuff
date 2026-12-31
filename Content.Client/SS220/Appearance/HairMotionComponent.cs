// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;

namespace Content.Client.SS220.Appearance;

[RegisterComponent]
public sealed partial class HairMotionComponent : Component
{
    internal readonly Dictionary<string, HairLayer> Layers = new();
    internal ShaderInstance? Shader;
    internal EntityUid Parent;
    internal Vector2 Position;
    internal Vector2 FilteredSpeed;
    internal Vector2 Bend;
    internal Vector2 BendSpeed;
    internal float Stride;
    internal bool Active;

    internal sealed class HairLayer(SpriteComponent.Layer layer)
    {
        public readonly SpriteComponent.Layer Layer = layer;
        public Vector2 BaseOffset;
        public Vector2 AppliedOffset;
        public Angle BaseRotation;
        public Angle AppliedRotation;
        public bool Transformed;
    }
}
