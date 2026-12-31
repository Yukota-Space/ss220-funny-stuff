// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.IO;
using Content.Shared.SS220.TTS;
using Content.Shared.SS220.TTS.Prototypes;
using Content.Shared.SS220.TTS.Systems;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client.SS220.TTS;

public sealed partial class TtsSystem
{
    [Dependency] private IGameTiming _previewTiming = default!;

    public event Action? VoicePreviewChanged;
    public ProtoId<TtsVoicePrototype>? PreviewVoice { get; private set; }

    private EntityUid? _previewPlayback;
    private uint _previewRequest;
    private bool _previewSent;
    private TimeSpan _previewExpires;

    private void InitializePreview()
    {
        SubscribeNetworkEvent<TtsVoiceTestFailedEvent>(OnVoiceTestFailed);
        // Do not offer unconfirmed prototype voices while joining a server.
        SetSpeakerCatalog(TtsProvider.NTTS, []);
        SetSpeakerCatalog(TtsProvider.Silero, []);
        SetSpeakerCatalog(TtsProvider.Derp, []);
        SubscribeNetworkEvent<TtsVoiceCatalogEvent>(args =>
        {
            SetSpeakerCatalog(TtsProvider.NTTS, args.NttsSpeakers);
            SetSpeakerCatalog(TtsProvider.Silero, args.SileroSpeakers);
            SetSpeakerCatalog(TtsProvider.Derp, args.DerpConfigured ? null : []);
        });
    }

    public void RequestVoiceTest(ProtoId<TtsVoicePrototype> voiceId)
    {
        if (PreviewVoice == voiceId)
        {
            StopVoicePreview();
            return;
        }

        StopVoicePreview();
        if (_player.LocalSession == null)
            return;

        if (++_previewRequest == 0)
            _previewRequest++;

        PreviewVoice = voiceId;
        _previewExpires = _previewTiming.RealTime + TimeSpan.FromSeconds(40);
        VoicePreviewChanged?.Invoke();
        UpdateVoicePreview();
    }

    public void StopVoicePreview()
    {
        if (PreviewVoice == null)
            return;

        PreviewVoice = null;
        _previewSent = false;
        if (_previewPlayback is { } playing && TryComp(playing, out AudioComponent? audio))
        {
            audio.Started = true;
            audio.StopPlaying();
            QueueDel(playing);
        }

        _previewPlayback = null;
        VoicePreviewChanged?.Invoke();
    }

    private void UpdateVoicePreview()
    {
        if (PreviewVoice is not { } voice)
            return;

        if (_player.LocalSession is not { } session
            || _previewPlayback is { } playing && !HasComp<AudioComponent>(playing)
            || _previewPlayback == null && _previewTiming.RealTime >= _previewExpires)
        {
            StopVoicePreview();
            return;
        }

        if (_previewSent || IsVoiceTestCooldowned(session))
            return;

        _previewSent = true;
        RaiseNetworkEvent(new RequestTtsVoiceTestEvent(voice, _previewRequest));
        SetVoiceTestCooldown(session, DefaultVoiceTestRequestCooldown);
    }

    private void OnVoiceTestFailed(TtsVoiceTestFailedEvent args)
    {
        if (args.RequestId == _previewRequest)
            StopVoicePreview();
    }

    private void PlayVoicePreview(PlayTtsMessageData data)
    {
        if (!_previewSent || PreviewVoice == null || data.TtsMetadata.PreviewId != _previewRequest
            || _previewPlayback != null)
            return;

        if (data.TtsData is not TtsAudioBufferData { Length: > 0 } buffer)
        {
            StopVoicePreview();
            return;
        }

        using var input = new MemoryStream(buffer.Buffer, 0, buffer.Length);
        try
        {
            var stream = _audioManager.LoadAudioOggVorbis(input);
            _previewPlayback = _audio.PlayGlobal(stream, null, AudioParams.Default.WithVolume(GetVolume(TtsKind.VoiceTest)))?.Entity;
        }
        catch (Exception exception)
        {
            Log.Warning($"Voice preview could not be decoded: {exception.Message}");
        }

        if (_previewPlayback == null)
            StopVoicePreview();
    }
}
