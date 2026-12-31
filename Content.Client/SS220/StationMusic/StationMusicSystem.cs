using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Content.Shared.SS220.Acoustics;
using Content.Shared.SS220.StationMusic;
using Robust.Client.Audio;
using Robust.Client.UserInterface;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Components;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.Client.SS220.StationMusic;

public sealed class StationMusicSystem : EntitySystem
{
    [Dependency] private readonly IAudioManager _manager = default!;
    [Dependency] private readonly AudioSystem _audio = default!;
    [Dependency] private readonly IFileDialogManager _dialogs = default!;
    [Dependency] private readonly IGameTiming _time = default!;

    private sealed class Track(StationMusicBegin message)
    {
        public StationMusicPlayback State = message.State;
        public NetCoordinates Location = message.Coordinates;
        public StationMusicBuffer? Incoming = new(message.Size);
        public AudioStream? Stream;
        public EntityUid? Audio;
        public int AppliedRevision;
    }

    public event Action? Changed;
    private readonly Dictionary<int, Track> _tracks = new();
    private NetEntity _uploadJukebox;
    private bool _pending, _selecting;
    private int _sent, _uploadId, _epoch;
    private byte[]? _selected;
    private TimeSpan _deadline;
    private StationMusicResult _status;

    public StationMusicResult Status(NetEntity jukebox) => jukebox == _uploadJukebox ? _status : StationMusicResult.Idle;
    public bool CanSelect(NetEntity jukebox) => !_pending && !_selecting;
    public bool CanUpload(NetEntity jukebox) => CanSelect(jukebox) && jukebox == _uploadJukebox && _selected != null;
    public StationMusicPlayback? GetPlayback(EntityUid jukebox)
    {
        if (!TryGetNetEntity(jukebox, out var net))
            return null;
        return _tracks.Values.FirstOrDefault(t => t.State.Jukebox == net.Value)?.State;
    }

    public float GetPosition(StationMusicPlayback state) => Math.Clamp(state.Position +
        (state.Paused ? 0 : (float) Math.Max(0, (_time.CurTime - state.Reference).TotalSeconds)), 0, state.Duration);

    public override void Initialize()
    {
        SubscribeNetworkEvent<StationMusicGrant>(OnGrant);
        SubscribeNetworkEvent<StationMusicBegin>(OnBegin);
        SubscribeNetworkEvent<StationMusicPart>(OnPart);
        SubscribeNetworkEvent<StationMusicPlayback>(state =>
        {
            if (_tracks.TryGetValue(state.Id, out var track) && state.Revision >= track.State.Revision)
                track.State = state;
        });
        SubscribeNetworkEvent<StationMusicEnd>(msg =>
        {
            if (_tracks.Remove(msg.Id, out var track))
                Release(track);
        });
        SubscribeNetworkEvent<StationMusicReply>(msg =>
        {
            if (_uploadJukebox != msg.Jukebox)
                return;
            _pending = msg.Result == StationMusicResult.Encoding;
            if (_pending)
                _deadline = _time.RealTime + TimeSpan.FromSeconds(60);
            else if (msg.Result != StationMusicResult.UploadInterrupted && msg.Result != StationMusicResult.Timeout)
                _selected = null;
            SetStatus(msg.Result);
        });
    }

    public void OpenUpload(NetEntity jukebox)
    {
        if (!_pending && !_selecting)
        {
            if (_uploadJukebox != jukebox)
            {
                _selected = null;
                _status = StationMusicResult.Idle;
            }
            _uploadJukebox = jukebox;
        }
    }

    public override void Shutdown()
    {
        _epoch++;
        foreach (var track in _tracks.Values)
            Release(track);
        _tracks.Clear();
        _selected = null;
        _selecting = _pending = false;
    }

    public async Task SelectFile(NetEntity jukebox)
    {
        if (!CanSelect(jukebox))
            return;
        OpenUpload(jukebox);
        var epoch = _epoch;
        _selecting = true;
        _selected = null;
        Changed?.Invoke();
        try
        {
            var filters = new FileDialogFilters(new FileDialogFilters.Group("mp3"));
            using var file = await _dialogs.OpenFile(filters, FileAccess.Read, FileShare.ReadWrite);
            if (file == null || epoch != _epoch)
                return;
            if (file.CanSeek && file.Length > StationMusicLimits.Input)
            { SetStatus(StationMusicResult.TooLarge); return; }
            using var contents = new MemoryStream();
            var buffer = new byte[65536];
            int read;
            while ((read = await file.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                if (epoch != _epoch)
                    return;
                if (contents.Length + read > StationMusicLimits.Input)
                { SetStatus(StationMusicResult.TooLarge); return; }
                contents.Write(buffer, 0, read);
            }
            if (epoch != _epoch)
                return;
            var data = contents.ToArray();
            if (!StationMusicFile.HasLayerThreeHeader(data))
            { Log.Warning($"Jukebox MP3 header not recognized, {data.Length} bytes");
                SetStatus(StationMusicResult.UnsupportedFormat); return; }
            _selected = data;
            SetStatus(StationMusicResult.Selected);
        }
        catch (Exception ex)
        {
            if (epoch == _epoch)
            {
                Log.Warning($"Jukebox MP3 local read failure: {ex.GetType().Name}");
                SetStatus(StationMusicResult.FileReadFailed);
            }
        }
        finally
        {
            if (epoch == _epoch)
            {
                _selecting = false;
                Changed?.Invoke();
            }
        }
    }

    public void Upload(NetEntity jukebox)
    {
        if (!CanUpload(jukebox) || _selected == null)
            return;
        _pending = true;
        _sent = _uploadId = 0;
        _deadline = _time.RealTime + TimeSpan.FromSeconds(45);
        SetStatus(StationMusicResult.Uploading);
        RaiseNetworkEvent(new StationMusicOffer(jukebox, _selected.Length));
    }

    private void OnGrant(StationMusicGrant msg)
    {
        if (!_pending || _uploadJukebox != msg.Jukebox || _selected == null || msg.Id <= 0 ||
            msg.Offset != _sent || (_uploadId != 0 && _uploadId != msg.Id))
            return;
        _uploadId = msg.Id;
        _deadline = _time.RealTime + TimeSpan.FromSeconds(45);
        for (var i = 0; i < StationMusicLimits.Burst && _sent < _selected.Length; i++)
        {
            var chunk = _selected.AsSpan(_sent, Math.Min(StationMusicLimits.Chunk, _selected.Length - _sent)).ToArray();
            RaiseNetworkEvent(new StationMusicUpload(msg.Id, _sent, chunk));
            _sent += chunk.Length;
        }
    }

    private void OnBegin(StationMusicBegin msg)
    {
        if (msg.State.Id <= 0 || msg.Size is <= 0 or > StationMusicLimits.Output ||
            _tracks.Count >= StationMusicLimits.Active || _tracks.ContainsKey(msg.State.Id))
            return;
        _tracks.Add(msg.State.Id, new Track(msg));
        RaiseNetworkEvent(new StationMusicReady(msg.State.Id));
    }

    private void OnPart(StationMusicPart msg)
    {
        if (!_tracks.TryGetValue(msg.Id, out var track) || track.Incoming is not { } data)
            return;
        if (data.Accept(msg.Offset, msg.Bytes, data.Data.Length) == ChunkReceipt.Invalid)
        {
            Log.Warning($"Jukebox MP3 download sequence invalid: track {msg.Id}");
            if (_uploadJukebox == track.State.Jukebox)
                SetStatus(StationMusicResult.UploadInterrupted);
            _tracks.Remove(msg.Id); Release(track); return;
        }
        if (!data.Complete)
            return;
        track.Incoming = null;
        try
        {
            if (StationMusicFile.BroadcastDuration(data.Data) is <= 0 or > StationMusicLimits.Seconds)
                throw new InvalidOperationException();
            using var input = new MemoryStream(data.Data, writable: false);
            track.Stream = _manager.LoadAudioOggVorbis(input);
        }
        catch (Exception ex)
        {
            Log.Warning($"Jukebox MP3 playback preparation failed: {ex.GetType().Name}");
            if (_uploadJukebox == track.State.Jukebox)
                SetStatus(StationMusicResult.PlaybackFailed);
            _tracks.Remove(msg.Id);
            Release(track);
        }
    }

    public override void FrameUpdate(float frameTime)
    {
        if (_pending && _time.RealTime >= _deadline)
        {
            _pending = false;
            SetStatus(StationMusicResult.Timeout);
        }

        foreach (var track in _tracks.Values)
        {
            if (track.Audio is { } oldAudio && !Exists(oldAudio))
            {
                track.Audio = null;
                track.AppliedRevision = 0;
            }
            if (track.Stream == null || track.AppliedRevision == track.State.Revision ||
                _time.CurTime < track.State.Reference)
                continue;
            var state = track.State;
            var position = GetPosition(state);
            if (track.Audio is { } old && Exists(old) && !state.Paused &&
                TryComp<AudioComponent>(old, out var comp) && Math.Abs(comp.PlaybackPosition - position) < 0.18f)
            {
                _audio.SetGain(old, state.Gain, comp);
                track.AppliedRevision = state.Revision;
                continue;
            }

            StopSource(track);
            if (state.Paused || position >= track.Stream.Length.TotalSeconds)
            {
                track.AppliedRevision = state.Revision;
                continue;
            }
            if (!TryGetEntity(track.Location.NetEntity, out var parent) || !TryComp(parent, out TransformComponent? _))
                continue;
            var coords = new EntityCoordinates(parent.Value, track.Location.Position);
            var parameters = AudioParams.Default.WithMaxDistance(StationSpeakerStreamComponent.AudibleRadius)
                .WithVolume(SharedAudioSystem.GainToVolume(Math.Clamp(state.Gain, 0, 1)))
                .WithPlayOffset(position);
            if (_audio.PlayStatic(track.Stream, coords, null, parameters) is { } playing)
            {
                track.Audio = playing.Entity;
                track.AppliedRevision = state.Revision;
            }
        }
    }

    private void StopSource(Track track)
    {
        if (track.Audio is { } audio && TryComp<AudioComponent>(audio, out var comp))
        {
            comp.Started = true;
            comp.StopPlaying();
            Del(audio);
        }
        track.Audio = null;
    }

    private void Release(Track track)
    {
        StopSource(track);
        track.Stream?.Dispose();
        track.Stream = null;
    }

    private void SetStatus(StationMusicResult status)
    {
        _status = status;
        Changed?.Invoke();
    }
}