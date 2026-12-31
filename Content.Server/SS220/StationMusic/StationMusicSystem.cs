using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Content.Shared.Audio.Jukebox;
using Content.Shared.GameTicking;
using Content.Shared.Interaction;
using Content.Shared.SS220.Acoustics;
using Content.Shared.SS220.CCVars;
using Content.Shared.SS220.StationMusic;
using Content.Server.Power.EntitySystems;
using Robust.Server.GameObjects;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server.SS220.StationMusic;

public sealed class StationMusicSystem : EntitySystem
{
    [Dependency] private readonly IConfigurationManager _cfg = default!;
    [Dependency] private readonly ISharedPlayerManager _players = default!;
    [Dependency] private readonly IGameTiming _time = default!;
    [Dependency] private readonly SharedUserInterfaceSystem _ui = default!;
    [Dependency] private readonly SharedInteractionSystem _interaction = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;

    private sealed class Track(EntityUid jukebox, NetUserId owner, int id, int size)
    {
        public EntityUid Jukebox { get; } = jukebox;
        public NetUserId Owner { get; } = owner;
        public int Id { get; } = id;
        public StationMusicBuffer? Input = new(size);
        public byte[]? Data;
        public int Received;
        public int Revision = 1;
        public float Position, Duration, Gain = 1;
        public bool Paused, Stopped;
        public TimeSpan LastChunk, Reference, PauseExpiry;
        public Task<StationMusicEncoder.Result>? Job;
        public CancellationTokenSource? Cancel;
        public readonly Dictionary<NetUserId, int> Offsets = new();
    }

    private readonly Dictionary<EntityUid, Track> _tracks = new();
    private readonly Dictionary<NetUserId, TimeSpan> _offers = new(), _retry = new();
    private int _generation;
    private TimeSpan _nextListenerUpdate;
    private float _budget;
    private const float HearingRange = StationSpeakerStreamComponent.AudibleRadius + 5f;

    public override void Initialize()
    {
        SubscribeNetworkEvent<StationMusicOffer>(OnOffer);
        SubscribeNetworkEvent<StationMusicUpload>(OnUpload);
        SubscribeNetworkEvent<StationMusicReady>(OnReady);
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ =>
        {
            foreach (var track in _tracks.Values)
                End(track, StationMusicResult.Stopped);
        });
        _players.PlayerStatusChanged += OnStatus;
    }

    public override void Shutdown()
    {
        _players.PlayerStatusChanged -= OnStatus;
        foreach (var track in _tracks.Values)
        {
            track.Cancel?.Cancel();
            track.Cancel?.Dispose();
        }
    }

    private bool ValidJukebox(EntityUid uid)
    {
        return !TerminatingOrDeleted(uid) && HasComp<JukeboxComponent>(uid) &&
            TryComp(uid, out TransformComponent? xform) && xform.Anchored &&
            xform.MapID != MapId.Nullspace && xform.ParentUid == (xform.GridUid ?? xform.MapUid) &&
            MetaData(uid).VisibilityMask == EyeComponent.DefaultVisibilityMask && this.IsPowered(uid, EntityManager);
    }

    private bool MayUpload(ICommonSession player, EntityUid jukebox)
    {
        return player.Status == SessionStatus.InGame && player.AttachedEntity is { } actor &&
            ValidJukebox(jukebox) && _ui.IsUiOpen(jukebox, JukeboxUiKey.Key, actor) &&
            _interaction.InRangeAndAccessible(actor, jukebox, _ui.GetUiRange(jukebox, JukeboxUiKey.Key));
    }

    private void OnOffer(StationMusicOffer msg, EntitySessionEventArgs e)
    {
        var player = e.SenderSession;
        var user = player.UserId;
        var now = _time.RealTime;
        if (_offers.TryGetValue(user, out var last) && now < last)
            return;
        _offers[user] = now + TimeSpan.FromSeconds(2);
        void Reply(StationMusicResult status) => RaiseNetworkEvent(new StationMusicReply(msg.Jukebox, status), player);
        if (!_cfg.GetCVar(CCVars220.StationMusicEnabled)) { Reply(StationMusicResult.Disabled); return; }
        if (!TryGetEntity(msg.Jukebox, out var jukebox) || !MayUpload(player, jukebox.Value))
        { Reply(StationMusicResult.Denied); return; }
        if (msg.Size is < 4 or > StationMusicLimits.Input) { Reply(StationMusicResult.TooLarge); return; }
        if (_tracks.Count >= StationMusicLimits.Active || _tracks.ContainsKey(jukebox.Value) ||
            _tracks.Values.Any(t => t.Owner == user && !t.Stopped && t.Data == null))
        { Reply(StationMusicResult.Busy); return; }
        if (_retry.TryGetValue(user, out var until) && now < until) { Reply(StationMusicResult.Cooldown); return; }
        _retry[user] = now + TimeSpan.FromSeconds(Math.Clamp(_cfg.GetCVar(CCVars220.StationMusicCooldown), 5, 3600));
        _generation = _generation == int.MaxValue ? 1 : _generation + 1;
        var track = new Track(jukebox.Value, user, _generation, msg.Size) { LastChunk = now };
        _tracks.Add(jukebox.Value, track);
        RaiseNetworkEvent(new StationMusicGrant(msg.Jukebox, track.Id, 0), player);
    }

    private void OnUpload(StationMusicUpload msg, EntitySessionEventArgs e)
    {
        var track = _tracks.Values.FirstOrDefault(t => t.Id == msg.Id && t.Owner == e.SenderSession.UserId);
        if (track?.Input is not { } target)
            return;
        if (!MayUpload(e.SenderSession, track.Jukebox))
        { End(track, StationMusicResult.Denied); return; }
        var receipt = target.Accept(msg.Offset, msg.Bytes, target.GrantedEnd);
        if (receipt == ChunkReceipt.Invalid)
        {
            Log.Warning($"Jukebox MP3 unexpected chunk: transfer {track.Id}, offset {msg.Offset}, size {msg.Bytes?.Length}, granted end {target.GrantedEnd}");
            End(track, StationMusicResult.UploadInterrupted);
            return;
        }
        if (receipt == ChunkReceipt.Duplicate)
            return;
        track.Received = target.Received;
        track.LastChunk = _time.RealTime;
        if (!target.Complete)
        {
            if (track.Received % (StationMusicLimits.Chunk * StationMusicLimits.Burst) == 0)
                RaiseNetworkEvent(new StationMusicGrant(GetNetEntity(track.Jukebox), track.Id, track.Received), e.SenderSession);
            return;
        }
        track.Input = null;
        track.Cancel = new CancellationTokenSource();
        track.Job = StationMusicEncoder.EncodeAsync(target.Data, track.Cancel.Token);
        Reply(track, StationMusicResult.Encoding);
    }

    public override void Update(float frameTime)
    {
        var now = _time.RealTime;
        var scan = now >= _nextListenerUpdate;
        if (scan)
        {
            _nextListenerUpdate = now + TimeSpan.FromSeconds(0.25);
            foreach (var (id, when) in _retry.ToArray())
                if (now >= when) _retry.Remove(id);
        }
        _budget = Math.Min(_budget + Math.Max(0, frameTime) * 1536 * 1024, 4 * StationMusicLimits.Chunk);
        if (_tracks.Count == 0)
            return;
        foreach (var track in _tracks.Values.ToArray())
        {
            if (!track.Stopped && (!_cfg.GetCVar(CCVars220.StationMusicEnabled) || !ValidJukebox(track.Jukebox)))
                End(track, StationMusicResult.Stopped);
            if (track.Input != null && now - track.LastChunk > TimeSpan.FromSeconds(30))
                End(track, StationMusicResult.Timeout);
            if (track.Job is { IsCompleted: true } job)
            {
                track.Job = null;
                track.Cancel?.Dispose();
                track.Cancel = null;
                if (job.IsFaulted)
                    Log.Warning($"Jukebox MP3 encoder failed: {job.Exception?.GetBaseException().GetType().Name}");
                if (!track.Stopped)
                {
                    var result = job.IsCompletedSuccessfully ? job.GetAwaiter().GetResult() : new(StationMusicResult.DecodeFailed);
                    if (result.Data is not { } data)
                    {
                        Log.Warning($"Jukebox MP3 conversion failed: {result.Status}, exit={result.ExitCode}");
                        End(track, result.Status);
                    }
                    else
                    {
                        track.Data = data;
                        track.Duration = (float) result.Duration;
                        track.Reference = _time.CurTime + TimeSpan.FromSeconds(1.5);
                        track.Gain = EntityManager.System<Content.Server.Audio.Jukebox.JukeboxSystem>().BeginImportedTrack(track.Jukebox);
                        Reply(track, StationMusicResult.Playing);
                    }
                }
            }
            if (track.Stopped)
            {
                if (track.Job == null)
                    _tracks.Remove(track.Jukebox);
                continue;
            }
            if (track.Data == null)
                continue;
            if (Position(track) >= track.Duration || (track.Paused && now >= track.PauseExpiry))
            { End(track, StationMusicResult.Stopped); continue; }
            if (scan)
                SubscribeNearby(track);
            Distribute(track);
        }
    }

    private void SubscribeNearby(Track track)
    {
        var origin = _transform.GetMapCoordinates(track.Jukebox);
        foreach (var player in _players.Sessions)
        {
            if (player.Status != SessionStatus.InGame || player.AttachedEntity is not { } listener)
                continue;
            if (TryComp<EyeComponent>(listener, out var eye) && eye.Target is { } eyeTarget)
                listener = eyeTarget;
            if (!TryComp(listener, out TransformComponent? xform) ||
                !origin.InRange(_transform.GetMapCoordinates(xform), HearingRange))
                continue;
            if (!track.Offsets.TryAdd(player.UserId, -1))
                continue;
            RaiseNetworkEvent(new StationMusicBegin(GetNetCoordinates(Transform(track.Jukebox).Coordinates),
                track.Data!.Length, State(track)), player);
        }
    }

    private void OnReady(StationMusicReady msg, EntitySessionEventArgs e)
    {
        var user = e.SenderSession.UserId;
        var track = _tracks.Values.FirstOrDefault(t => t.Id == msg.Id);
        if (track?.Data == null || !track.Offsets.TryGetValue(user, out var offset) || offset != -1)
            return;

        track.Offsets[user] = 0;
        RaiseNetworkEvent(State(track), e.SenderSession);
    }

    private void Distribute(Track track)
    {
        if (track.Data is not { } data || _budget < StationMusicLimits.Chunk)
            return;
        // Fairly distribute at most one chunk per listener per scan, sharing the global bandwidth budget.
        foreach (var (user, offset) in track.Offsets.ToArray().OrderBy(p => p.Value))
        {
            if (_budget < StationMusicLimits.Chunk)
                return;
            if (offset < 0 || offset >= data.Length || !_players.TryGetSessionById(user, out var player))
                continue;
            var bytes = data.AsSpan(offset, Math.Min(StationMusicLimits.Chunk, data.Length - offset)).ToArray();
            RaiseNetworkEvent(new StationMusicPart(track.Id, offset, bytes), player);
            _budget -= bytes.Length;
            track.Offsets[user] += bytes.Length;
        }
    }

    private float Position(Track t) => Math.Clamp(t.Position +
        (t.Paused ? 0 : (float) Math.Max(0, (_time.CurTime - t.Reference).TotalSeconds)), 0, t.Duration);

    private StationMusicPlayback State(Track track) => new(GetNetEntity(track.Jukebox), track.Id, track.Reference,
        track.Position, track.Duration, track.Gain, track.Paused, track.Revision);

    private void Sync(Track t)
    {
        t.Revision++;
        var state = State(t);
        foreach (var user in t.Offsets.Keys)
            if (_players.TryGetSessionById(user, out var player))
                RaiseNetworkEvent(state, player);
    }

    public bool TrySetPlaying(EntityUid uid, bool playing)
    {
        if (!_tracks.TryGetValue(uid, out var t) || t.Data == null || t.Stopped)
            return false;
        if (t.Paused == !playing)
            return true;
        t.Position = Position(t);
        t.Reference = _time.CurTime;
        t.Paused = !playing;
        t.PauseExpiry = _time.RealTime + TimeSpan.FromMinutes(10);
        Sync(t);
        return true;
    }

    public bool TrySeek(EntityUid uid, float position)
    {
        if (!_tracks.TryGetValue(uid, out var t) || t.Data == null || t.Stopped)
            return false;
        if (!float.IsFinite(position))
            return true;
        t.Position = Math.Clamp(position, 0, t.Duration);
        t.Reference = _time.CurTime;
        Sync(t);
        return true;
    }

    public void SetGain(EntityUid uid, float gain)
    {
        if (!_tracks.TryGetValue(uid, out var t) || t.Data == null || t.Stopped || !float.IsFinite(gain))
            return;
        t.Gain = Math.Clamp(gain, 0, 1);
        Sync(t);
    }

    public void Stop(EntityUid uid)
    {
        if (_tracks.TryGetValue(uid, out var track))
            End(track, StationMusicResult.Stopped);
    }

    private void Reply(Track track, StationMusicResult result)
    {
        if (_players.TryGetSessionById(track.Owner, out var session) &&
            TryGetNetEntity(track.Jukebox, out var net))
            RaiseNetworkEvent(new StationMusicReply(net.Value, result), session);
    }

    private void End(Track track, StationMusicResult result)
    {
        if (track.Stopped)
            return;
        track.Cancel?.Cancel();
        track.Stopped = true;
        if (result is not StationMusicResult.Stopped)
            Log.Warning($"Jukebox MP3 stopped: {result}, transfer {track.Id}, received {track.Received} bytes");
        foreach (var user in track.Offsets.Keys)
            if (_players.TryGetSessionById(user, out var player))
                RaiseNetworkEvent(new StationMusicEnd(track.Id), player);
        Reply(track, result);
        track.Input = null;
        track.Data = null;
        track.Offsets.Clear();
    }

    private void OnStatus(object? _, SessionStatusEventArgs args)
    {
        if (args.NewStatus != SessionStatus.Disconnected)
            return;
        var id = args.Session.UserId;
        _offers.Remove(id);
        foreach (var t in _tracks.Values)
        {
            t.Offsets.Remove(id);
            if (t.Owner == id && t.Data == null)
                End(t, StationMusicResult.Stopped);
        }
    }
}