// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Shared.Body;
using Content.Shared.Buckle.Components;
using Content.Shared.Climbing.Components;
using Content.Shared.Construction.Components;
using Content.Shared.Doors.Components;
using Content.Shared.Fluids.Components;
using Content.Shared.Ghost;
using Content.Shared.Item;
using Content.Shared.Mobs.Components;
using Content.Shared.Movement.Components;
using Content.Shared.Throwing;
using Content.Shared.Wall;
using Robust.Client.ComponentTrees;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Depth = Content.Shared.DrawDepth.DrawDepth;

namespace Content.Client.SS220.Visibility;

public sealed partial class SS220VisibilityObserverSystem
{
    [Dependency] private readonly SpriteTreeSystem _spriteTree = default!;
    [Dependency] private readonly SpriteSystem _sprites = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly IGameTiming _wallTiming = default!;

    private const int MaxCaptureSprites = 8192;
    private const int MaxWallCorners = 8192;
    private readonly List<Entity<SpriteComponent, TransformComponent>> _candidates = new();
    private readonly List<StaticSprite> _static = new();
    private readonly List<UIBox2> _blocked = new();
    private readonly List<UIBox2> _wallCorners = new();
    private Matrix3x2 _wallProjection;
    private long _wallViewport;
    private uint? _wallFrame;
    private Box2 _wallView;
    private bool _wallOverflow;

    private struct CandidateBuffer(List<Entity<SpriteComponent, TransformComponent>> sprites)
    {
        public readonly List<Entity<SpriteComponent, TransformComponent>> Sprites = sprites;
        public bool Overflow;
    }

    private readonly record struct StaticSprite(EntityUid Uid, SpriteComponent Sprite, TransformComponent Xform,
        Vector2 Center, Angle FacingCamera, float Bottom);

    // scratch already contains the grids/decals. Nothing drawn here is written to memory until the
    // caller validates the actual lit scene and the native hard-FOV stencil for that same pixel.
    public void DrawStaticSprites(IRenderHandle handle, IClydeViewport viewport, Box2Rotated worldBounds, ShaderInstance erase)
    {
        if (viewport.Eye is not { } eye || _players.LocalEntity is not { } observer ||
            !TryComp(observer, out TransformComponent? viewer) || (viewer.GridUid ?? viewer.MapUid) is not { } viewRoot)
            return;

        var scale = eye.Scale * viewport.RenderScale;
        var worldToPixel = viewport.GetWorldToLocalMatrix();
        var screen = handle.DrawingHandleScreen;
        _candidates.Clear();
        _static.Clear();
        _blocked.Clear();
        try
        {
            var found = new CandidateBuffer(_candidates);
            _spriteTree.QueryAabb(ref found, static (ref CandidateBuffer set, in ComponentTreeEntry<SpriteComponent> entry) =>
            {
                if (set.Sprites.Count == MaxCaptureSprites)
                {
                    set.Overflow = true;
                    return false;
                }
                set.Sprites.Add((entry.Uid, entry.Component, entry.Transform));
                return true;
            }, eye.Position.MapId, worldBounds);
            if (found.Overflow)
            {
                // A partially classified crowded frame could retain unmasked actors. Skip it wholesale.
                screen.SetTransform(Matrix3x2.Identity);
                screen.UseShader(erase);
                screen.DrawRect(UIBox2.FromDimensions(Vector2.Zero, (Vector2) viewport.Size), Color.Black);
                return;
            }
            foreach (var (uid, sprite, xform) in _candidates)
            {
                if (!sprite.Visible || sprite.ContainerOccluded || sprite.Color.A <= 0f)
                    continue;

                var depth = (Depth) sprite.DrawDepth;
                if (depth < Depth.FloorTiles)
                    continue;

                var (position, rotation) = _transform.GetWorldPositionRotation(xform);
                var worldBox = _sprites.CalculateBounds((uid, sprite), position, rotation, eye.Rotation);
                var pixels = worldToPixel.TransformBox(worldBox);
                if (MayRememberSprite(uid, sprite, xform, depth, viewRoot))
                {
                    _static.Add(new(uid, sprite, xform, Vector2.Transform(position, worldToPixel),
                        rotation + eye.Rotation, pixels.Top));
                }
                else
                {
                    // A missing actor's pixels cannot be replaced with current floor/props under them.
                    // An invalid sample keeps the previous observation instead of stamping an actor silhouette.
                    _blocked.Add(new(pixels.Left - 1f, pixels.Bottom - 1f, pixels.Right + 1f, pixels.Top + 1f));
                }
            }

            _static.Sort(static (a, b) =>
            {
                var c = a.Sprite.DrawDepth.CompareTo(b.Sprite.DrawDepth);
                if (c != 0)
                    return c;
                c = a.Sprite.RenderOrder.CompareTo(b.Sprite.RenderOrder);
                if (c != 0)
                    return c;
                c = a.Bottom.CompareTo(b.Bottom);
                return c != 0 ? c : a.Uid.CompareTo(b.Uid);
            });

            screen.SetTransform(Matrix3x2.Identity);
            screen.UseShader(null);
            foreach (var item in _static)
            {
                // DrawEntity sets up a screen-space synthetic eye. Supply the original combined RSI
                // facing exactly once so the result follows rotated station and shuttle views.
                handle.DrawEntity(item.Uid, item.Center, scale, item.FacingCamera, Angle.Zero,
                    item.Sprite.EnableDirectionOverride ? item.Sprite.DirectionOverride : null,
                    item.Sprite, item.Xform, _transform);
            }

            screen.SetTransform(Matrix3x2.Identity);
            screen.UseShader(erase);
            foreach (var box in _blocked)
                screen.DrawRect(box, Color.Black);

            _wallCorners.Clear();
            _wallProjection = worldToPixel;
            _wallView = worldBounds.CalcBoundingBox().Enlarged(1.1f);
            _wallOverflow = false;
            _wallViewport = viewport.Id;
            _wallFrame = _wallTiming.CurFrame;
        }
        finally
        {
            _blocked.Clear();
            _static.Clear();
            _candidates.Clear();
            screen.SetTransform(Matrix3x2.Identity);
            screen.UseShader(null);
        }
    }

    internal bool IsSamplingWallCorners(IClydeViewport viewport) =>
        _wallFrame == _wallTiming.CurFrame && _wallViewport == viewport.Id;

    internal void RecordNativeWallCorner(Vector2 position, Angle rotation)
    {
        // fov_corner.png is a 32x32 tile whose opaque black quarter is exactly the lower left
        // 16x16 pixels. Use the actual rotations emitted by the native overlay, before bloom.
        if (_wallOverflow || !_wallView.Contains(position))
            return;
        if (_wallCorners.Count == MaxWallCorners)
        {
            _wallOverflow = true;
            return;
        }

        var projection = Matrix3Helpers.CreateTransform(position, rotation) * _wallProjection;
        var box = projection.TransformBox(new Box2(-0.5f, -0.5f, 0f, 0f));
        _wallCorners.Add(new(box.Left - 1f, box.Bottom - 1f, box.Right + 1f, box.Top + 1f));
    }

    internal void MaskNativeWallCorners(IRenderHandle render, IClydeViewport viewport, IRenderTexture scratch, ShaderInstance erase)
    {
        if (!IsSamplingWallCorners(viewport))
            return;

        try
        {
            if (_wallCorners.Count == 0)
                return;
            render.RenderInRenderTarget(scratch, () =>
            {
                var screen = render.DrawingHandleScreen;
                screen.SetTransform(Matrix3x2.Identity);
                screen.UseShader(erase);
                if (_wallOverflow)
                    screen.DrawRect(UIBox2.FromDimensions(Vector2.Zero, (Vector2) viewport.Size), Color.White);
                else
                {
                    foreach (var box in _wallCorners)
                        screen.DrawRect(box, Color.White);
                }
                screen.UseShader(null);
            }, null);
        }
        finally
        {
            StopSamplingWallCorners();
        }
    }

    private void StopSamplingWallCorners()
    {
        _wallFrame = null;
        _wallOverflow = false;
        _wallCorners.Clear();
    }

    private bool MayRememberSprite(EntityUid uid, SpriteComponent sprite, TransformComponent xform, Depth depth, EntityUid viewRoot)
    {
        // Items in hands, worn inventory, occupied machinery, nested sprites and incorporeal eyes
        // must never become part of the static layer, irrespective of their current draw depth.
        if (xform.ParentUid != viewRoot || (xform.GridUid ?? xform.MapUid) != viewRoot ||
            HasComp<MobStateComponent>(uid) || HasComp<BodyComponent>(uid) || HasComp<ActorComponent>(uid) ||
            HasComp<InputMoverComponent>(uid) || HasComp<EyeComponent>(uid) || HasComp<GhostComponent>(uid) ||
            HasComp<ThrownItemComponent>(uid) || sprite.GetScreenTexture || sprite.PostShader != null)
            return false;

        var allowed = depth switch
        {
            Depth.Puddles => xform.Anchored && HasComp<PuddleComponent>(uid),
            Depth.Doors or Depth.BlastDoors => xform.Anchored && HasComp<DoorComponent>(uid),
            Depth.Walls or Depth.WallTops => xform.Anchored,
            Depth.FloorTiles => xform.Anchored,
            Depth.FloorObjects or Depth.HighFloorObjects or Depth.Objects or Depth.SmallObjects or
                Depth.WallMountedItems or Depth.LargeObjects => xform.Anchored &&
                    (HasComp<AnchorableComponent>(uid) || HasComp<StrapComponent>(uid) ||
                     HasComp<WallMountComponent>(uid) || HasComp<ClimbableComponent>(uid) ||
                     HasComp<OccluderComponent>(uid) || HasComp<DoorComponent>(uid)),
            Depth.Items => HasComp<ItemComponent>(uid) && TryComp<PhysicsComponent>(uid, out var body) &&
                body.LinearVelocity.LengthSquared() < 0.0001f && MathF.Abs(body.AngularVelocity) < 0.01f,
            _ => false,
        };
        if (!allowed)
            return false;

        // A material that can sample the live framebuffer must not be re-used for a memory image.
        foreach (var entry in sprite.AllLayers)
        {
            if (!entry.Visible)
                continue;
            if (entry is not SpriteComponent.Layer layer || layer.Shader != null || layer.CopyToShaderParameters != null)
                return false;
        }
        return true;
    }
}
