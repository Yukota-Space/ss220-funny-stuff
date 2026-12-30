// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Numerics;
using Content.Shared.SS220.Acoustics;
using Robust.Server.GameStates;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Components;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Player;

namespace Content.Server.SS220.Acoustics;

public sealed class StationSpeakerSystem : EntitySystem
{
    [Dependency] private readonly SharedAudioSystem _audio = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly ISharedPlayerManager _players = default!;
    [Dependency] private readonly PvsOverrideSystem _pvs = default!;

    private const float EnterRadius = StationSpeakerStreamComponent.AudibleRadius + 5f;
    private const float LeaveRadius = EnterRadius + 4f;
    private readonly Dictionary<ICommonSession, MapCoordinates> _listeners = new();
    private readonly List<ICommonSession> _leaving = new();
    private float _remaining;

    public override void Initialize()
    {
        SubscribeLocalEvent<StationSpeakerStreamComponent, ComponentShutdown>(OnShutdown);
    }

    public EntityUid? Play(EntityUid emitter, SoundSpecifier sound, float gain)
    {
        var source = Transform(emitter);
        var extended = CanBroadcast(emitter, source);
        var location = extended ? source.Coordinates : new EntityCoordinates(emitter, Vector2.Zero);
        var parameters = AudioParams.Default
            .WithMaxDistance(StationSpeakerStreamComponent.AudibleRadius)
            .WithVolume(SharedAudioSystem.GainToVolume(gain));

        if (_audio.PlayPvs(sound, location, parameters) is not { } stream)
            return null;

        var speaker = EnsureComp<StationSpeakerStreamComponent>(stream.Entity);
        speaker.Emitter = emitter;
        speaker.Extended = extended;
        speaker.Subscribers = new();
        Dirty(stream.Entity, speaker);
        _remaining = 0f;
        return stream.Entity;
    }

    public override void Update(float frameTime)
    {
        _remaining -= frameTime;
        if (_remaining > 0f)
            return;

        _remaining = 0.25f;
        var streams = EntityQueryEnumerator<StationSpeakerStreamComponent, AudioComponent, TransformComponent>();
        if (!streams.MoveNext(out var uid, out var speaker, out var audio, out var xform))
            return;

        _listeners.Clear();
        foreach (var session in _players.Sessions)
        {
            if (session.Status != SessionStatus.InGame || session.AttachedEntity is not { } listener)
                continue;

            if (TryComp<EyeComponent>(listener, out var eye) && eye.Target is { } target)
                listener = target;

            if (TryComp(listener, out TransformComponent? view) && view.MapID != MapId.Nullspace)
                _listeners[session] = _transform.GetMapCoordinates(view);
        }

        do
        {
            UpdateStream(uid, speaker, audio, xform);
        }
        while (streams.MoveNext(out uid, out speaker, out audio, out xform));
        _listeners.Clear();
    }

    private void UpdateStream(EntityUid uid, StationSpeakerStreamComponent speaker, AudioComponent audio, TransformComponent xform)
    {
        if (speaker.Subscribers is not { } subscribers)
            return;

        if (!TryComp(speaker.Emitter, out TransformComponent? source) || TerminatingOrDeleted(speaker.Emitter))
        {
            Release(uid, subscribers);
            _audio.Stop(uid, audio);
            return;
        }

        var extended = CanBroadcast(speaker.Emitter, source);
        if (!extended || audio.State != AudioState.Playing)
            Release(uid, subscribers);

        var location = extended ? source.Coordinates : new EntityCoordinates(speaker.Emitter, Vector2.Zero);
        if (!location.Equals(xform.Coordinates))
            _transform.SetCoordinates(uid, location);

        if (speaker.Extended != extended)
        {
            speaker.Extended = extended;
            Dirty(uid, speaker);
        }

        if (!extended || audio.State != AudioState.Playing)
            return;

        var origin = _transform.GetMapCoordinates(source);
        _leaving.Clear();
        foreach (var session in subscribers)
        {
            if (!_listeners.TryGetValue(session, out var position) || !origin.InRange(position, LeaveRadius))
                _leaving.Add(session);
        }

        foreach (var session in _leaving)
        {
            _pvs.RemoveSessionOverride(uid, session);
            subscribers.Remove(session);
        }
        _leaving.Clear();

        foreach (var (session, position) in _listeners)
        {
            if (origin.InRange(position, EnterRadius) && subscribers.Add(session))
                _pvs.AddSessionOverride(uid, session);
        }
    }

    private bool CanBroadcast(EntityUid emitter, TransformComponent source)
    {
        return source.Anchored && source.MapID != MapId.Nullspace &&
               source.ParentUid == (source.GridUid ?? source.MapUid) &&
               MetaData(emitter).VisibilityMask == EyeComponent.DefaultVisibilityMask;
    }

    private void OnShutdown(Entity<StationSpeakerStreamComponent> ent, ref ComponentShutdown args)
    {
        if (ent.Comp.Subscribers is { } subscribers)
            Release(ent, subscribers);
    }

    private void Release(EntityUid stream, HashSet<ICommonSession> subscribers)
    {
        foreach (var session in subscribers)
            _pvs.RemoveSessionOverride(stream, session);

        subscribers.Clear();
    }
}
