// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Text;
using Content.Shared.SS220.TTS.Prototypes;
using Content.Shared.SS220.TTS.Requirements;
using Content.Shared.SS220.TTS.Systems;
using Robust.Shared.Prototypes;

namespace Content.Shared.SS220.TTS;

/// <summary>A selectable voice, configured as a prototype or advertised by the local model.</summary>
public sealed record TtsVoice(
    string ID,
    string Name,
    string Description,
    TtsProvider Provider,
    string Speaker,
    IReadOnlyList<ProtoId<TtsVoiceCategoryPrototype>> Categories,
    TtsVoiceRequirement? Requirement,
    bool EditorHidden)
{
    private const string SileroPrefix = "SileroLocal_";
    private const string NttsPrefix = "NTTSLocal_";

    internal static TtsVoice FromPrototype(TtsVoicePrototype voice)
    {
        return new TtsVoice(voice.ID, voice.Name, voice.Description, voice.Provider, voice.Speaker, voice.Categories,
            voice.Requirement, voice.EditorHidden);
    }

    internal static TtsVoice FromLocalSpeaker(TtsProvider provider, string speaker)
    {
        var prefix = provider == TtsProvider.Silero ? SileroPrefix : NttsPrefix;
        var id = prefix + Convert.ToHexString(Encoding.UTF8.GetBytes(speaker));
        return new TtsVoice(id, speaker, string.Empty, provider, speaker, [], null, false);
    }

    internal static bool IsLocalSpeakerId(TtsProvider provider, string id)
    {
        if (provider is not (TtsProvider.NTTS or TtsProvider.Silero))
            return false;

        var prefix = provider == TtsProvider.Silero ? SileroPrefix : NttsPrefix;
        if (!id.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var suffix = id.AsSpan(prefix.Length);
        if (suffix.Length is < 2 or > 384 || suffix.Length % 2 != 0)
            return false;

        foreach (var character in suffix)
        {
            if (character is not (>= '0' and <= '9' or >= 'A' and <= 'F'))
                return false;
        }

        return true;
    }
}

