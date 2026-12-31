// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Shared.SS220.CCVars;
using Content.Shared.SS220.Ipc;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Configuration;
using Robust.Shared.Prototypes;

namespace Content.Client.SS220.Appearance;

public sealed class HairMotionSystem : EntitySystem
{
    [Dependency] private readonly IConfigurationManager _config = default!;
    [Dependency] private readonly IEyeManager _eyes = default!;
    [Dependency] private readonly SpriteSystem _sprites = default!;
    [Dependency] private readonly SharedTransformSystem _transforms = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;

    private static readonly ProtoId<ShaderPrototype> HairShader = "SS220HairMotion";
    private bool _enabled;

    public override void Initialize()
    {
        base.Initialize();
        Subs.CVar(_config, CCVars220.HairPhysics, SetEnabled, true);
        SubscribeLocalEvent<HairMotionComponent, ComponentShutdown>(OnShutdown);
    }

    public void Track(Entity<SpriteComponent?> body, string key)
    {
        if (HasComp<IpcComponent>(body) || !_sprites.TryGetLayer(body, key, out var layer, false))
            return;

        var motion = EnsureComp<HairMotionComponent>(body);
        if (motion.Layers.TryGetValue(key, out var current))
        {
            if (current.Layer == layer)
                return;

            Restore(current, motion.Shader);
        }

        motion.Layers[key] = new(layer);
    }

    public void Untrack(EntityUid body, string key)
    {
        if (!TryComp<HairMotionComponent>(body, out var motion) ||
            !motion.Layers.Remove(key, out var binding))
            return;

        Restore(binding, motion.Shader);
        if (motion.Layers.Count == 0)
            Reset(motion, releaseShader: true);
    }

    private void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (enabled)
            return;

        var query = AllEntityQuery<HairMotionComponent>();
        while (query.MoveNext(out var motion))
            Reset(motion, releaseShader: true);
    }

    private void OnShutdown(Entity<HairMotionComponent> ent, ref ComponentShutdown args)
    {
        Reset(ent.Comp, releaseShader: true);
        ent.Comp.Layers.Clear();
    }

    public override void FrameUpdate(float frameTime)
    {
        if (!_enabled || frameTime <= 0f)
            return;

        // Exact damped-spring solution for a constant target over this frame.
        const float damping = 11f;
        const float frequency = 12f;
        var decay = MathF.Exp(-damping * frameTime);
        var cosine = MathF.Cos(frequency * frameTime);
        var sine = MathF.Sin(frequency * frameTime) / frequency;
        var velocityFilter = 1f - MathF.Exp(-20f * frameTime);
        var eye = _eyes.CurrentEye;
        var query = EntityQueryEnumerator<HairMotionComponent, SpriteComponent, TransformComponent>();
        while (query.MoveNext(out var motion, out var sprite, out var transform))
        {
            if (motion.Layers.Count == 0)
                continue;

            var pos = transform.LocalPosition;
            var step = pos - motion.Position;
            motion.Position = pos;
            if (motion.Parent != transform.ParentUid || !sprite.AddToTree ||
                transform.MapID != eye.Position.MapId || frameTime > 0.12f || step.LengthSquared() > 0.75f * 0.75f)
            {
                Reset(motion);
                motion.Parent = transform.ParentUid;
                continue;
            }

            if (!motion.Active && step == Vector2.Zero)
                continue;

            var relative = _transforms.GetWorldRotation(transform) - transform.LocalRotation;
            var actual = relative + eye.Rotation;
            if (!sprite.NoRotation)
            {
                var facing = actual + transform.LocalRotation;
                actual -= sprite.SnapCardinals ? facing - facing.RoundToCardinalAngle() : facing;
            }

            var velocity = (actual - sprite.Rotation).RotateVec(step) / frameTime;
            motion.FilteredSpeed += (Vector2.Clamp(velocity, new(-10f), new(10f)) - motion.FilteredSpeed) * velocityFilter;
            var speed = motion.FilteredSpeed.Length();
            motion.Stride = (motion.Stride + step.Length() * 4.8f) % MathF.Tau;
            var bounce = MathF.Sin(motion.Stride) * MathF.Min(speed * 0.18f, 0.85f);
            var target = new Vector2(
                Math.Clamp(-motion.FilteredSpeed.X * 0.58f, -2.8f, 2.8f) + bounce * 0.4f,
                Math.Clamp(-motion.FilteredSpeed.Y * 0.26f, -1.35f, 1.35f) + bounce);
            var displacement = motion.Bend - target;
            var velocityTerm = motion.BendSpeed + damping * displacement;
            motion.Bend = target + decay * (displacement * cosine + velocityTerm * sine);
            motion.BendSpeed = decay * (motion.BendSpeed * cosine -
                (damping * motion.BendSpeed + (damping * damping + frequency * frequency) * displacement) * sine);

            if (speed < 0.015f && motion.Bend.LengthSquared() < 0.0004f && motion.BendSpeed.LengthSquared() < 0.01f)
            {
                Reset(motion);
                motion.Parent = transform.ParentUid;
                continue;
            }

            motion.Active = true;
            Draw(motion);
        }
    }

    private void Draw(HairMotionComponent motion)
    {
        foreach (var binding in motion.Layers.Values)
        {
            var layer = binding.Layer;
            if (!layer.Visible)
            {
                Restore(binding, motion.Shader);
                continue;
            }

            // Preserve displacement, stencil and unshaded materials. For those layers,
            // pivot the native frame around the scalp instead of replacing its material.
            if ((layer.Shader == null || layer.Shader == motion.Shader) && layer.ShaderPrototype == null &&
                layer.ActualRsi is { Size.X: >= 16, Size.Y: >= 16 })
            {
                if (binding.Transformed)
                    Restore(binding, motion.Shader);

                motion.Shader ??= _prototypes.Index(HairShader).InstanceUnique();
                layer.Shader = motion.Shader;
            }
            else
            {
                Pivot(binding, motion.Bend);
            }
        }

        motion.Shader?.SetParameter("BendPixels", motion.Bend);
    }

    private void Pivot(HairMotionComponent.HairLayer binding, Vector2 bend)
    {
        var layer = binding.Layer;
        if (!binding.Transformed || layer.Offset != binding.AppliedOffset)
            binding.BaseOffset = layer.Offset;
        if (!binding.Transformed || layer.Rotation != binding.AppliedRotation)
            binding.BaseRotation = layer.Rotation;

        var tilt = new Angle(bend.X * 0.075f);
        var pivot = new Vector2(0, 0.24f);
        binding.AppliedOffset = binding.BaseOffset + binding.BaseRotation.RotateVec(pivot - tilt.RotateVec(pivot))
            + new Vector2(0, bend.Y * 0.004f);
        binding.AppliedRotation = binding.BaseRotation + tilt;
        _sprites.LayerSetOffset(layer, binding.AppliedOffset);
        _sprites.LayerSetRotation(layer, binding.AppliedRotation);
        binding.AppliedOffset = layer.Offset;
        binding.AppliedRotation = layer.Rotation;
        binding.Transformed = true;
    }

    private void Restore(HairMotionComponent.HairLayer binding, ShaderInstance? shader)
    {
        var layer = binding.Layer;
        if (shader != null && layer.Shader == shader)
            layer.Shader = null;

        if (!binding.Transformed)
            return;

        if (layer.Offset == binding.AppliedOffset)
            _sprites.LayerSetOffset(layer, binding.BaseOffset);
        if (layer.Rotation == binding.AppliedRotation)
            _sprites.LayerSetRotation(layer, binding.BaseRotation);
        binding.Transformed = false;
    }

    private void Reset(HairMotionComponent motion, bool releaseShader = false)
    {
        if (motion.Active)
        {
            foreach (var binding in motion.Layers.Values)
                Restore(binding, motion.Shader);
        }

        if (releaseShader)
        {
            motion.Shader?.Dispose();
            motion.Shader = null;
        }

        motion.Active = false;
        motion.Parent = EntityUid.Invalid;
        motion.FilteredSpeed = Vector2.Zero;
        motion.Bend = Vector2.Zero;
        motion.BendSpeed = Vector2.Zero;
        motion.Stride = 0f;
    }
}
