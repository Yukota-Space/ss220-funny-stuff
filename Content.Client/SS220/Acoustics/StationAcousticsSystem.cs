// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using System.Threading;
using Content.Shared.Doors.Components;
using Content.Shared.Physics;
using Content.Shared.SS220.Acoustics;
using Content.Shared.SS220.CCVars;
using Robust.Client.Audio;
using Robust.Client.Player;
using Robust.Shared;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Components;
using Robust.Shared.Audio.Effects;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Configuration;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;

namespace Content.Client.SS220.Acoustics;

public sealed class StationAcousticsSystem : EntitySystem
{
    [Dependency] private readonly AudioSystem _audio = default!;
    [Dependency] private readonly SharedPhysicsSystem _physics = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly IPlayerManager _players = default!;
    [Dependency] private readonly IConfigurationManager _config = default!;

    [Dependency] private readonly IPrototypeManager _prototypes = default!;

    private const float ProbeRange = 18f;
    private const int SurfaceMask = (int) (CollisionGroup.Impassable | CollisionGroup.InteractImpassable);
    private static readonly Vector2[] ProbeDirections = CreateProbeDirections();
    private readonly float[] _probeDistances = new float[ProbeDirections.Length];
    private readonly Dictionary<EntityUid, EntityUid> _routed = new();
    private bool _enabled;
    private float _rayLength;
    private float _sampleRemaining;
    private float _audioInterval;
    private float _audioRemaining;
    private float _pvsRadius;
    private bool _pvsEnabled;
    private int _nativeMixRan;
    private EntityUid? _lastAuxiliary;
    private EntityUid? _configuredEffect;
    private float _echoMultiplier = 1f;
    private float _configuredMultiplier;
    private EntityQuery<StationSpeakerStreamComponent> _speakers;
    private float _air = 1f;
    private MapId _map;
    private NetEntity _listenerNet;
    private byte _pressure = 20;
    private string? _candidate;
    private string? _room;
    private int _stableSamples;

    public override void Initialize()
    {
        UpdatesAfter.Add(typeof(AudioSystem));
        _speakers = GetEntityQuery<StationSpeakerStreamComponent>();
        Subs.CVar(_config, CVars.NetPVS, enabled => _pvsEnabled = enabled, true);
        Subs.CVar(_config, CVars.NetMaxUpdateRange, size => _pvsRadius = MathF.Max(1f, size) * 0.5f, true);
        Subs.CVar(_config, CVars.AudioTickRate, rate =>
        {
            _audioInterval = 1f / Math.Max(1, rate);
            _audioRemaining = MathF.Min(_audioRemaining, _audioInterval);
        }, true);
        Subs.CVar(_config, CCVars220.StationAcoustics, enabled => _enabled = enabled, true);
        Subs.CVar(_config, CCVars220.StationEchoMultiplier, value =>
            _echoMultiplier = float.IsFinite(value) ? Math.Clamp(value, 0f, 2f) : 1f, true);
        Subs.CVar(_config, CVars.AudioRaycastLength, range => _rayLength = range, true);
        SubscribeNetworkEvent<AcousticPressureEvent>(OnPressure);
        SubscribeLocalEvent<AudioComponent, EntityTerminatingEvent>(OnAudioTerminating);
        _audio.GetOcclusionOverride += GetOcclusion;
    }

    public override void Shutdown()
    {
        _audio.GetOcclusionOverride -= GetOcclusion;
        MixAudio(MapCoordinates.Nullspace, null, false);
        _routed.Clear();
    }

    public override void FrameUpdate(float frameTime)
    {
        _audioRemaining -= frameTime;
        var scheduled = _audioRemaining <= 0f;
        if (scheduled)
            _audioRemaining = MathF.Max(0f, _audioInterval + _audioRemaining);

        var nativeMixRan = Interlocked.Exchange(ref _nativeMixRan, 0) != 0;
        var mixUpdated = scheduled || nativeMixRan;
        var listener = _audio.GetListenerCoordinates();
        if (!_enabled || listener.MapId == MapId.Nullspace || _players.LocalEntity is not { } player)
        {
            if (_routed.Count > 0)
                MixAudio(listener, null, false);

            _lastAuxiliary = null;

            _map = MapId.Nullspace;
            _room = _candidate = null;
            _stableSamples = 0;
            _air = 1f;
            _sampleRemaining = 0f;
            return;
        }

        if (_map != listener.MapId)
        {
            _map = listener.MapId;
            _room = _candidate = null;
            _stableSamples = 0;
            _sampleRemaining = 0f;
        }

        var air = _listenerNet == GetNetEntity(player) ? _pressure / 20f : 1f;
        if (_air != air)
        {
            var difference = air - _air;
            _air = MathF.Abs(difference) < 0.0001f ? air : _air + difference * (1f - MathF.Exp(-frameTime * 7f));
        }
        _sampleRemaining -= frameTime;
        if (_sampleRemaining <= 0f)
        {
            _sampleRemaining = 0.16f;
            var sampled = SampleRoom(listener, player);
            if (sampled != _candidate)
            {
                _candidate = sampled;
                _stableSamples = 1;
            }
            else if (++_stableSamples >= 2)
            {
                _room = sampled;
                _stableSamples = 2;
            }
        }

        EntityUid? auxiliary = null;
        if (_air >= 0.2f && _room != null && _echoMultiplier > 0f)
            auxiliary = GetRoomAuxiliary(_room);

        if (mixUpdated || auxiliary != _lastAuxiliary)
            MixAudio(listener, auxiliary, true);

        _lastAuxiliary = auxiliary;
    }

    private EntityUid? GetRoomAuxiliary(string room)
    {
        if (!_audio.Auxiliaries.TryGetValue(room, out var slot) ||
            !TryComp<AudioAuxiliaryComponent>(slot, out var aux) ||
            aux.Effect is not { } effectUid)
            return null;

        if (slot == _lastAuxiliary && effectUid == _configuredEffect && _echoMultiplier == _configuredMultiplier)
            return slot;

        if (!TryComp<AudioEffectComponent>(effectUid, out var effect) ||
            !_prototypes.TryIndex<AudioPresetPrototype>(room, out var preset))
            return null;

        var gain = Math.Clamp(preset.Gain * _echoMultiplier, 0f, 1f);
        if (MathF.Abs(effect.Gain - gain) > 0.00001f)
        {
            _audio.SetEffectPreset(effectUid, effect, ScaledReverb(preset, gain));
            // OpenAL snapshots effect parameters when the effect is attached to a slot.
            _audio.SetEffect(slot, aux, effectUid);
        }

        _configuredEffect = effectUid;
        _configuredMultiplier = _echoMultiplier;
        return slot;
    }

    private static ReverbProperties ScaledReverb(AudioPresetPrototype preset, float gain) => new()
    {
        Density = preset.Density,
        Diffusion = preset.Diffusion,
        Gain = gain,
        GainHF = preset.GainHF,
        GainLF = preset.GainLF,
        DecayTime = preset.DecayTime,
        DecayHFRatio = preset.DecayHFRatio,
        DecayLFRatio = preset.DecayLFRatio,
        ReflectionsGain = preset.ReflectionsGain,
        ReflectionsDelay = preset.ReflectionsDelay,
        ReflectionsPan = preset.ReflectionsPan,
        LateReverbGain = preset.LateReverbGain,
        LateReverbDelay = preset.LateReverbDelay,
        LateReverbPan = preset.LateReverbPan,
        EchoTime = preset.EchoTime,
        EchoDepth = preset.EchoDepth,
        ModulationTime = preset.ModulationTime,
        ModulationDepth = preset.ModulationDepth,
        AirAbsorptionGainHF = preset.AirAbsorptionGainHF,
        HFReference = preset.HFReference,
        LFReference = preset.LFReference,
        RoomRolloffFactor = preset.RoomRolloffFactor,
        DecayHFLimit = preset.DecayHFLimit,
    };

    private void OnPressure(AcousticPressureEvent message)
    {
        _listenerNet = message.Listener;
        _pressure = message.Pressure;
    }

    private void OnAudioTerminating(Entity<AudioComponent> entity, ref EntityTerminatingEvent args)
    {
        _routed.Remove(entity);
    }

    private void MixAudio(MapCoordinates listener, EntityUid? auxiliary, bool applyGains)
    {
        if (!applyGains && _routed.Count == 0)
            return;

        var sounds = AllEntityQuery<AudioComponent, TransformComponent>();
        while (sounds.MoveNext(out var uid, out var audio, out var transform))
        {
            var owned = _routed.TryGetValue(uid, out var assigned) && audio.Auxiliary == assigned;
            var positional = applyGains && !audio.Global && (audio.Flags & AudioFlags.GridAudio) == 0 &&
                             transform.MapID == listener.MapId;
            var distanceSquared = float.PositiveInfinity;
            if (positional && audio.Started && audio.State == AudioState.Playing)
            {
                var delta = _transform.GetWorldPosition(transform) - listener.Position;
                distanceSquared = delta.LengthSquared();
                ApplySoftEdge(uid, audio, delta, distanceSquared);
            }

            if (audio.Auxiliary != null && !owned)
            {
                _routed.Remove(uid);
                continue;
            }

            EntityUid? desired = null;
            if (auxiliary is { } effect && distanceSquared <= ProbeRange * ProbeRange &&
                (audio.Flags & AudioFlags.NoOcclusion) == 0 && audio.Occlusion < (owned ? 1.8f : 1.35f))
            {
                desired = effect;
            }

            if (audio.Auxiliary == desired)
            {
                if (!owned)
                    _routed.Remove(uid);
                continue;
            }

            _audio.SetAuxiliary(uid, audio, desired);
            if (desired is { } attached)
                _routed[uid] = attached;
            else
                _routed.Remove(uid);
        }
    }

    private void ApplySoftEdge(EntityUid uid, AudioComponent audio, Vector2 delta, float distanceSquared)
    {
        var range = audio.Params.MaxDistance;
        if (!float.IsFinite(range) || range <= 0f || distanceSquared > range * range)
            return;

        var start = EdgeStart(range);
        var gain = distanceSquared <= start * start ? 1f : EdgeGain(MathF.Sqrt(distanceSquared), start, range);

        var publicSpeaker = _speakers.TryGetComponent(uid, out var speaker);
        var ordinaryRange = range <= SharedAudioSystem.DefaultSoundRange || publicSpeaker;
        if (_pvsEnabled && ordinaryRange && range > _pvsRadius && !IsClientSide(uid) &&
            (audio.Flags & AudioFlags.NoOcclusion) == 0 &&
            speaker?.Extended != true)
        {
            var pvsDistance = MathF.Max(MathF.Abs(delta.X), MathF.Abs(delta.Y));
            gain = MathF.Min(gain, EdgeGain(pvsDistance, EdgeStart(_pvsRadius), _pvsRadius));
        }

        if (gain < 1f)
            audio.Gain = gain == 0f ? 0f : SharedAudioSystem.VolumeToGain(audio.Params.Volume) * gain;
    }

    private static float EdgeStart(float range) => range - MathF.Min(range * 0.35f, 8f);

    private static float EdgeGain(float distance, float start, float end)
    {
        if (distance <= start)
            return 1f;
        if (distance >= end)
            return 0f;

        var remaining = (end - distance) / (end - start);
        return remaining * remaining * (3f - 2f * remaining);
    }

    private string? SampleRoom(MapCoordinates listener, EntityUid player)
    {
        var enclosedRays = 0;
        var hitDistance = 0f;
        var closestSpan = ProbeRange * 2f;
        var longestSpan = 0f;
        var doors = 0;
        var distances = _probeDistances;

        for (var i = 0; i < ProbeDirections.Length; i++)
        {
            var ray = new CollisionRay(listener.Position, ProbeDirections[i], SurfaceMask);
            var hits = _physics.IntersectRay(listener.MapId, ray, ProbeRange, player, returnOnFirstHit: false);
            distances[i] = ProbeRange;

            foreach (var hit in hits)
            {
                // Impassable fixtures and closed, sound-blocking doors form the room boundary.
                if (hit.Distance < 0.12f)
                    continue;

                distances[i] = hit.Distance;
                enclosedRays++;
                hitDistance += hit.Distance;
                if (HasComp<DoorComponent>(hit.HitEntity))
                    doors++;
                break;
            }

            if (enclosedRays + ProbeDirections.Length - i - 1 < ProbeDirections.Length / 2)
                return null;
        }

        if (enclosedRays < ProbeDirections.Length / 2)
            return null;

        for (var i = 0; i < distances.Length / 2; i++)
        {
            var span = distances[i] + distances[i + distances.Length / 2];
            closestSpan = MathF.Min(closestSpan, span);
            longestSpan = MathF.Max(longestSpan, span);
        }

        var average = hitDistance / enclosedRays;
        if (closestSpan < 5f && longestSpan > closestSpan * 2.5f)
            return "StationAcousticsPassage";
        if (enclosedRays < 9 || doors > enclosedRays / 2)
            return "StationAcousticsOpen";
        if (average < 3.4f)
            return "StationAcousticsCabin";

        return average < 6.7f ? "StationAcousticsRoom" : "StationAcousticsHangar";
    }

    // The engine invokes this from its audio workers. Pressure and settings are sampled on the main thread.
    private float GetOcclusion(MapCoordinates listener, Vector2 delta, float distance, EntityUid? ignored)
    {
        Interlocked.Exchange(ref _nativeMixRan, 1);

        var active = _enabled && _map == listener.MapId;
        var mask = active ? SurfaceMask : _audio.OcclusionCollisionMask;
        var occlusion = 0f;
        if (distance > 0.1f && _rayLength > 0f)
        {
            var direction = delta / distance;
            var range = MathF.Min(distance, _rayLength);
            var ray = new CollisionRay(listener.Position, direction, mask);
            occlusion = _physics.IntersectRayPenetration(listener.MapId, ray, range, ignored);

            // A nearby open doorway can pass sound around an edge that blocks the direct path.
            if (active && occlusion > 0.4f && distance < 9f)
            {
                var side = new Vector2(-direction.Y, direction.X) * 0.55f;
                var left = new CollisionRay(listener.Position + side, direction, mask);
                var diffracted = _physics.IntersectRayPenetration(listener.MapId, left, range, ignored);
                if (diffracted > 0f)
                {
                    var right = new CollisionRay(listener.Position - side, direction, mask);
                    diffracted = MathF.Min(diffracted, _physics.IntersectRayPenetration(listener.MapId, right, range, ignored));
                }
                occlusion = MathF.Min(occlusion, 0.4f + 0.65f * diffracted);
            }
        }

        if (!active)
            return occlusion;

        var rarefaction = 1f - _air;
        var airLoss = distance * (0.012f + 0.035f * rarefaction);
        var vacuumLoss = 22f * rarefaction * rarefaction * Math.Clamp(distance / 2.5f, 0f, 1f);
        return 1.45f * occlusion + airLoss + vacuumLoss;
    }

    private static Vector2[] CreateProbeDirections()
    {
        var directions = new Vector2[12];
        for (var i = 0; i < directions.Length; i++)
        {
            var angle = i * MathF.Tau / directions.Length;
            directions[i] = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        }

        return directions;
    }
}
