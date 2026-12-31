using Content.Shared.Inventory;
using Content.Shared.SS220.CCVars;
using Content.Shared.SS220.TTS.Components;
using Content.Shared.SS220.TTS.Prototypes;
using Content.Shared.SS220.TTS.Requirements;
using Robust.Shared.Configuration;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Content.Shared.SS220.TTS.Systems;

public abstract partial class SharedTtsSystem : EntitySystem
{
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IGameTiming _timing = default!;

    public const string TtsCommandsPrefix = "tts.";

    public event Action<TtsProvider, bool>? OnTtsProviderStateChanged;
    public event Action? VoiceCatalogChanged;

    protected bool TtsEnabled = false;

    private readonly HashSet<TtsProvider> _enabledProviders = [];
    private readonly Dictionary<TtsProvider, HashSet<string>> _speakerCatalogs = [];
    private readonly Dictionary<TtsProvider, List<TtsVoice>> _localVoices = [];
    private readonly Dictionary<string, TtsVoice> _voicesById = new(StringComparer.Ordinal);

    public static readonly TtsVoicePreferences DefaultVoicePreferences = new()
    {
        [TtsProvider.Silero] = "Barney",
        [TtsProvider.NTTS] = "father_grigori",
        [TtsProvider.Derp] = "Derp_cavejohnson"
    };

    public static readonly TtsVoicePreferences DefaultAnnouncementVoicePreferences = new()
    {
        [TtsProvider.Silero] = "Glados",
        [TtsProvider.NTTS] = "glados",
        [TtsProvider.Derp] = "Derp_glados"
    };

    /// <summary>
    /// Providers implemented by the game server.
    /// </summary>
    public static bool IsProviderSelectable(TtsProvider provider)
    {
        return provider is TtsProvider.NTTS or TtsProvider.Silero or TtsProvider.Derp;
    }

    public override void Initialize()
    {
        _cfg.OnValueChanged(CCVars220.TtsEnabled, enabled =>
        {
            TtsEnabled = enabled;
            VoiceCatalogChanged?.Invoke();
        }, true);
        _cfg.OnValueChanged(CCVars220.TtsNTTSEnabled, v => UpdateProviderEnabled(TtsProvider.NTTS, v), true);
        _cfg.OnValueChanged(CCVars220.TtsSileroEnabled, v => UpdateProviderEnabled(TtsProvider.Silero, v), true);

        _cfg.OnValueChanged(CCVars220.TtsDerpEnabled, v => UpdateProviderEnabled(TtsProvider.Derp, v), true);

        InitializeVoiceCaches();
        InitializeVoiceTest();
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        UpdateVoiceTest();
    }

    public void SetVoicePreferences(Entity<TtsComponent?> entity, TtsVoicePreferences preferences, TtsVoiceRequirementCheckData? checkData = null)
    {
        if (checkData != null)
            preferences = RemoveNotAvailableVoices(preferences, checkData.Value);

        entity.Comp = EnsureComp<TtsComponent>(entity);
        entity.Comp.VoicePreferences = preferences;

        Dirty(entity);
    }

    /// <summary>
    /// Tries to get voice preferences for the specified <paramref name="entity"/>.
    /// </summary>
    /// <param name="allowOverride">Whether to allow overriding the entity's voice preferences via <see cref="GetTtsVoiceOverrideEvent"/>.</param>
    public bool TryGetVoicePreferences(Entity<TtsComponent?> entity, [NotNullWhen(true)] out TtsVoicePreferences? pref, bool allowOverride = true)
    {
        pref = null;
        if (!Resolve(entity, ref entity.Comp, logMissing: false))
            return false;

        pref = entity.Comp.VoicePreferences.Clone();
        if (allowOverride)
        {
            var ev = new GetTtsVoiceOverrideEvent();
            RaiseLocalEvent(entity, ev);

            pref.HardMergeWith(ev.Overrides, withIndexes: true);
        }

        return true;
    }

    /// <summary>
    /// Tries to get the currently available voice for the specified <paramref name="entity"/>, excluding those whose provider is disabled.
    /// </summary>
    /// <param name="allowOverride">Whether to allow overriding the entity's voice preferences via <see cref="GetTtsVoiceOverrideEvent"/>.</param>
    public bool TryGetAvailableVoice(Entity<TtsComponent?> entity, [NotNullWhen(true)] out TtsVoice? voice, bool allowOverride = true)
    {
        voice = null;
        return TryGetAvailableVoiceId(entity, out var id, allowOverride) && TryGetVoice(id, out voice);
    }

    /// <summary>
    /// Tries to get the currently available voice from the <paramref name="preferences"/>, excluding those whose provider is disabled.
    /// </summary>
    public bool TryGetAvailableVoice(TtsVoicePreferences preferences, [NotNullWhen(true)] out TtsVoice? voice)
    {
        voice = null;
        return TryGetAvailableVoiceId(preferences, out var voiceId) && TryGetVoice(voiceId, out voice);
    }

    /// <inheritdoc cref="TryGetAvailableVoice(Entity{TtsComponent?}, out TtsVoice?, bool)"/>
    public bool TryGetAvailableVoiceId(Entity<TtsComponent?> entity, [NotNullWhen(true)] out ProtoId<TtsVoicePrototype>? voiceId, bool allowOverride = true)
    {
        voiceId = null;
        if (!IsAnyProviderEnabled())
            return false;

        if (!TryGetVoicePreferences(entity, out var preferences, allowOverride))
            return false;

        return TryGetAvailableVoiceId(preferences, out voiceId);
    }

    /// <inheritdoc cref="TryGetAvailableVoice(TtsVoicePreferences, out TtsVoice?)"/>
    public bool TryGetAvailableVoiceId(TtsVoicePreferences preferences, [NotNullWhen(true)] out ProtoId<TtsVoicePrototype>? voiceId)
    {
        foreach (var (provider, id) in preferences)
        {
            if (TryGetVoice(id, out var voice) && voice.Provider == provider && IsVoiceOffered(voice))
            {
                voiceId = id;
                return true;
            }
        }

        return TryGetDefaultPreferredVoice(out voiceId);
    }

    public bool IsProviderEnabled(TtsProvider provider)
    {
        return TtsEnabled && IsProviderSelectable(provider) && _enabledProviders.Contains(provider);
    }

    public bool IsAnyProviderEnabled()
    {
        return TtsEnabled && _enabledProviders.Count != 0;
    }

    public bool TryGetDefaultPreferredVoice([NotNullWhen(true)] out ProtoId<TtsVoicePrototype>? protoId)
    {
        protoId = null;
        if (!IsAnyProviderEnabled())
            return false;

        foreach (var (_, id) in DefaultVoicePreferences)
        {
            if (!TryGetVoice(id, out var voice) || !IsVoiceOffered(voice))
                continue;

            protoId = id;
            return true;
        }

        // The bundled XTTS service can provide its own default recording.
        if (_speakerCatalogs.TryGetValue(TtsProvider.NTTS, out var speakers) && speakers.Contains("default")
            && TryGetVoice("default", out var configured) && configured.Provider == TtsProvider.NTTS
            && configured.Speaker == "default" && !configured.EditorHidden && configured.Requirement == null
            && IsVoiceOffered(configured))
        {
            protoId = new ProtoId<TtsVoicePrototype>(configured.ID);
            return true;
        }

        if (_localVoices.TryGetValue(TtsProvider.NTTS, out var localVoices))
        {
            var defaultVoice = localVoices.Find(voice => voice.Speaker == "default");
            if (defaultVoice != null && IsVoiceOffered(defaultVoice))
            {
                protoId = new ProtoId<TtsVoicePrototype>(defaultVoice.ID);
                return true;
            }
        }

        foreach (var voice in _voicesById.Values)
        {
            if (voice.EditorHidden || voice.Requirement != null || !IsVoiceOffered(voice))
                continue;

            protoId = new ProtoId<TtsVoicePrototype>(voice.ID);
            return true;
        }

        return false;
    }

    public bool IsVoiceOffered(TtsVoice voice)
    {
        return IsProviderEnabled(voice.Provider)
            && (!_speakerCatalogs.TryGetValue(voice.Provider, out var speakers) || speakers.Contains(voice.Speaker));
    }

    public bool TryGetVoice(ProtoId<TtsVoicePrototype>? id, [NotNullWhen(true)] out TtsVoice? voice)
    {
        voice = null;
        return id is { } key && _voicesById.TryGetValue(key.Id, out voice);
    }

    protected void SetSpeakerCatalog(TtsProvider provider, string[]? speakers)
    {
        if (speakers == null)
        {
            if (!_speakerCatalogs.Remove(provider))
                return;

            _localVoices.Remove(provider);
        }
        else
        {
            var names = speakers.ToHashSet(StringComparer.Ordinal);
            if (_speakerCatalogs.TryGetValue(provider, out var previous) && previous.SetEquals(names))
                return;

            _speakerCatalogs[provider] = names;
            var registered = _proto.EnumeratePrototypes<TtsVoicePrototype>()
                .Where(voice => voice.Provider == provider)
                .Select(voice => voice.Speaker)
                .ToHashSet(StringComparer.Ordinal);
            _localVoices[provider] = names.Where(speaker => !registered.Contains(speaker))
                .Order(StringComparer.Ordinal)
                .Select(speaker => TtsVoice.FromLocalSpeaker(provider, speaker))
                .ToList();
        }

        BuildVoiceCaches();
        VoiceCatalogChanged?.Invoke();
    }

    private void UpdateProviderEnabled(TtsProvider provider, bool enabled)
    {
        bool changed;
        if (enabled)
            changed = _enabledProviders.Add(provider);
        else
            changed = _enabledProviders.Remove(provider);

        if (changed)
            OnTtsProviderStateChanged?.Invoke(provider, enabled);
    }
}

/// <summary>
/// Event used to collect TTS voice preference overrides for an entity (e.g., from a voice mask).
/// </summary>
public sealed class GetTtsVoiceOverrideEvent() : EntityEventArgs, IInventoryRelayEvent
{
    public readonly TtsVoicePreferences Overrides = [];

    public SlotFlags TargetSlots => SlotFlags.MASK;
}

[Serializable, NetSerializable]
public enum TtsProvider : byte
{
    NTTS,
    Silero,
    Derp
}

[Serializable, NetSerializable]
public enum TtsKind : byte
{
    Say,
    Radio,
    Whisper,
    Announce,
    Telepathy,
    VoiceTest
}

[Serializable, NetSerializable]
public struct TtsMetadata
{
    public required TtsKind Kind;

    public TtsProvider? Provider;
    public string? ChannelPrototype;
    public NetEntity? Source;
    public NetEntity? PlayEntity;
    public uint PreviewId;
}

[Flags]
public enum AudioWithTTSPlayOperation : byte
{
    NotPlay = 1 << 0,
    PlayAudio = 1 << 1,
    PlayTTS = 1 << 2,

    PlayAll = PlayAudio | PlayTTS,
}
