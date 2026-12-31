using System.Linq;
using Content.Server.Chat.Systems;
using Content.Server.NPC.HTN;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Chat;
using Content.Shared.SS220.TTS;
using Content.Shared.SS220.TTS.Components;
using Content.Shared.SS220.TTS.Requirements;
using Content.Shared.SS220.TTS.Systems;
using Robust.Shared.Player;
using Robust.Shared.Random;

namespace Content.Server.SS220.TTS;

public partial class TtsSystem
{
    private void InitializeEntityAPI()
    {
        SubscribeLocalEvent<TtsComponent, MapInitEvent>(OnInit);
        SubscribeLocalEvent<TtsComponent, EntitySpokeEvent>(OnEntitySpoke);
        SubscribeLocalEvent<HTNComponent, TransformSpeechEvent>(OnNpcSpeech);

        SubscribeLocalEvent<RadioSpokeEvent>(OnRadioReceiveEvent);
        SubscribeLocalEvent<AnnouncementSpokeEvent>(OnAnnouncementSpoke);
        SubscribeLocalEvent<TelepathySpokeEvent>(OnTelepathySpoke);
    }

    private void OnInit(Entity<TtsComponent> ent, ref MapInitEvent args)
    {
        if (_prototypeManager.TryIndex(ent.Comp.RandomVoicePreferences, out var randomPreferences) && randomPreferences.Preferences.Count != 0)
        {
            var preferences = _random.Pick(randomPreferences.Preferences);
            SetVoicePreferences(ent.AsNullable(), preferences.Clone());
        }
    }

    private void OnNpcSpeech(EntityUid uid, HTNComponent brain, TransformSpeechEvent args)
    {
        if (uid != args.Sender || !IsAnyProviderEnabled() || HasComp<TtsComponent>(uid) || HasComp<ActorComponent>(uid)
            || !HasComp<MobStateComponent>(uid) || TryComp(uid, out MindContainerComponent? mind) && mind.HasMind)
            return;

        if (PickNpcVoice() is { } voice)
            SetVoicePreferences(uid, new TtsVoicePreferences { [voice.Provider] = voice.ID });
    }

    internal TtsVoice? PickNpcVoice(IReadOnlyTtsVoicePreferences? preferred = null,
        TtsVoiceRequirementCheckData? requirements = null, HashSet<(TtsProvider, string)>? reserved = null)
    {
        IEnumerable<TtsProvider> providers = Enum.GetValues<TtsProvider>();
        if (preferred != null)
            providers = preferred.Select(pair => pair.Key).Concat(providers).Distinct();

        foreach (var provider in providers)
        {
            if (!IsProviderEnabled(provider))
                continue;

            TtsVoice? available = null;
            TtsVoice? unused = null;
            var availableCount = 0;
            var unusedCount = 0;
            var speakers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var voice in EnumerateProviderVoices(provider))
            {
                if (voice.EditorHidden || !IsVoiceOffered(voice)
                    || voice.Requirement != null && (requirements is not { } check || !IsPassVoiceRequirements(voice, check))
                    || !speakers.Add(voice.Speaker))
                    continue;

                if (_random.Next(++availableCount) == 0)
                    available = voice;
                if (reserved != null && !reserved.Contains((provider, voice.Speaker)) && _random.Next(++unusedCount) == 0)
                    unused = voice;
            }

            if ((unused ?? available) is { } selected)
                return selected;
        }

        return null;
    }

    private void OnEntitySpoke(EntityUid uid, TtsComponent component, EntitySpokeEvent args)
    {
        if (args.IsRadio)
            return;

        HashSet<EntityUid> receivers = [];
        foreach (var receiver in Filter.Pvs(uid).Recipients)
        {
            if (receiver.AttachedEntity is { } ent)
                receivers.Add(ent);
        }

        if (!TryGetEntitySpeakerData(uid, out var speakerData))
            return;

        ITtsSpokeRequest request;
        if (args.ObfuscatedMessage != null)
        {
            request = new TtsWhisperRequest()
            {
                SpeakerData = speakerData.Value,
                Text = args.Message,
                ObfuscatedText = args.ObfuscatedMessage,
                Receivers = [.. EntitiesToSessions(receivers)]
            };
        }
        else
        {
            request = new TtsSayRequest()
            {
                SpeakerData = speakerData.Value,
                Text = args.Message,
                Receivers = [.. EntitiesToSessions(receivers)]
            };
        }

        if (args.LanguageMessage is { } languageMessage)
        {
            foreach (var langRequest in SplitRequestByLanguage(request, languageMessage))
                RunTtsRequestHandle(langRequest);

            return;
        }

        RunTtsRequestHandle(request);
    }

    private void OnRadioReceiveEvent(ref RadioSpokeEvent args)
    {
        if (!TryGetEntitySpeakerData(args.Source, out var speakerData))
            return;

        var receivers = new List<RadioEventReceiver>();
        foreach (var receiver in args.Receivers)
        {
            var ev = new RadioTtsSendAttemptEvent(args.Channel);
            RaiseLocalEvent(receiver.Actor, ev);

            if (!ev.Cancelled)
                receivers.Add(receiver);
        }

        var request = new TtsRadioRequest()
        {
            SpeakerData = speakerData.Value,
            Text = args.Message,
            ChannelPrototype = args.Channel.ID + args.Frequency?.ToString(),
            Receivers = receivers
        };

        RunTtsRequestHandle(request);
    }

    private void OnAnnouncementSpoke(AnnouncementSpokeEvent args)
    {
        var playSound = args.PlayAudioMask.HasFlag(AudioWithTTSPlayOperation.PlayAudio);
        var playTts = args.PlayAudioMask.HasFlag(AudioWithTTSPlayOperation.PlayTTS);
        TtsVoicePreferences? preferences = null;
        if (playTts)
        {
            preferences = new TtsVoicePreferences();
            if (TryGetVoice(args.SpokeVoiceId, out var voice))
                preferences.Add(voice.Provider, voice.ID);

            preferences.SoftMergeWith(DefaultAnnouncementVoicePreferences);
        }

        var request = new TtsAnnouncementRequest()
        {
            AnnouncementSound = playSound ? args.AnnouncementSound : null,
            Text = playTts ? args.Message : null,
            VoicePreferences = preferences,
            Receivers = [.. args.Source.Recipients]
        };

        RunTtsRequestHandle(request);
    }

    private void OnTelepathySpoke(TelepathySpokeEvent args)
    {
        if (args.Receivers.Length == 0)
            return;

        if (!TryGetEntitySpeakerData(args.Source, out var speakerData))
            return;

        var request = new TtsTelepathyRequest()
        {
            SpeakerData = speakerData.Value,
            Text = args.Message,
            ChannelPrototype = args.Channel,
            Receivers = [.. EntitiesToSessions(args.Receivers)],
        };

        RunTtsRequestHandle(request);
    }
}
