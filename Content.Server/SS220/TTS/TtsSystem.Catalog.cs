// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt

using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Content.Shared.SS220.CCVars;
using Content.Shared.SS220.TTS;
using Content.Shared.SS220.TTS.Systems;
using Robust.Shared.Player;
using Robust.Shared.Asynchronous;

namespace Content.Server.SS220.TTS;

public sealed partial class TtsSystem
{
    [Dependency] private ITaskManager _catalogTasks = default!;

    private readonly HttpClient _catalogClient = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly CatalogSource _sileroCatalog = new(TtsProvider.Silero);
    private readonly CatalogSource _nttsCatalog = new(TtsProvider.NTTS);
    private bool _derpConfigured;
    private string? LocalNttsCatalogRevision { get; set; }

    private void InitializeCatalog()
    {
        Subs.CVar(_cfg, CCVars220.TtsSileroApiUrl, url => SetCatalogAddress(_sileroCatalog, url), true);
        Subs.CVar(_cfg, CCVars220.TtsNTTSApiUrl, url => SetCatalogAddress(_nttsCatalog, url), true);
        Subs.CVar(_cfg, CCVars220.TtsDerpApiUrl, url =>
        {
            _derpConfigured = IsHttpEndpoint(url, out _);
            SetSpeakerCatalog(TtsProvider.Derp, _derpConfigured ? null : []);
            foreach (var session in _playerManager.Sessions)
                SendVoiceCatalog(session);
        }, true);
    }

    private static bool IsHttpEndpoint(string url, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? address)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out address) && address.Scheme is "http" or "https";
    }

    private void SetCatalogAddress(CatalogSource source, string url)
    {
        source.Revision++;
        source.Address = null;
        source.Remaining = 0f;
        source.Loading = false;
        if (source.Provider == TtsProvider.NTTS)
            LocalNttsCatalogRevision = null;

        var configured = IsHttpEndpoint(url, out var address);
        // Only the bundled /tts/ protocol guarantees the sibling /tts/voices endpoint.
        // A legacy service (including a loopback proxy) uses its configured prototypes.
        if (configured && address != null && address.IsLoopback && address.AbsolutePath.TrimEnd('/') == "/tts")
        {
            source.Address = new UriBuilder(address)
            {
                Path = address.AbsolutePath.TrimEnd('/') + "/voices",
                Query = string.Empty,
            }.Uri;
        }

        // null: hosted provider with its own prototype list; empty: local catalog not ready.
        PublishCatalog(source, configured && source.Address == null ? null : []);
    }

    private void UpdateCatalog(float frameTime)
    {
        UpdateCatalog(_sileroCatalog, frameTime);
        UpdateCatalog(_nttsCatalog, frameTime);
    }

    private void UpdateCatalog(CatalogSource source, float frameTime)
    {
        if (source.Address == null || source.Loading || !IsProviderEnabled(source.Provider))
            return;

        source.Remaining -= frameTime;
        if (source.Remaining > 0f)
            return;

        source.Loading = true;
        _ = FetchCatalog(source, source.Address, source.Revision);
    }

    private async Task FetchCatalog(CatalogSource source, Uri address, int revision)
    {
        string[]? speakers = null;
        string? fingerprint = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var response = await _catalogClient.GetFromJsonAsync<SpeakerCatalog>(address, timeout.Token);
            speakers = response?.Voices?.Where(speaker => !string.IsNullOrWhiteSpace(speaker) &&
                    speaker.Length <= 96 && System.Text.Encoding.UTF8.GetByteCount(speaker) <= 192 &&
                    !speaker.Any(char.IsControl))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(2048).ToArray();
            if (response?.Revision is { Length: 64 } hash && hash.All(Uri.IsHexDigit))
                fingerprint = hash;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException or ObjectDisposedException)
        {
            Log.Debug($"The local {source.Provider} voice catalog is unavailable.");
        }

        _catalogTasks.RunOnMainThread(() =>
        {
            if (revision != source.Revision)
                return;

            source.Loading = false;
            source.Remaining = speakers == null ? 16f : 90f;
            if (source.Provider == TtsProvider.NTTS)
                LocalNttsCatalogRevision = fingerprint;

            PublishCatalog(source, speakers ?? []);
        });
    }

    private void PublishCatalog(CatalogSource source, string[]? speakers)
    {
        if (speakers == null ? source.Speakers == null : source.Speakers?.SequenceEqual(speakers) == true)
            return;

        source.Speakers = speakers;
        SetSpeakerCatalog(source.Provider, speakers);
        foreach (var session in _playerManager.Sessions)
            SendVoiceCatalog(session);
    }

    private void SendVoiceCatalog(ICommonSession session)
    {
        if (session.Channel.IsConnected)
            RaiseNetworkEvent(new TtsVoiceCatalogEvent(_sileroCatalog.Speakers, _nttsCatalog.Speakers, _derpConfigured), session.Channel);
    }

    private sealed class CatalogSource(TtsProvider provider)
    {
        public readonly TtsProvider Provider = provider;
        public Uri? Address;
        public int Revision;
        public float Remaining;
        public bool Loading;
        public string[]? Speakers;
    }

    private sealed class SpeakerCatalog
    {
        [JsonPropertyName("voices")]
        public string[]? Voices { get; set; }

        [JsonPropertyName("revision")]
        public string? Revision { get; set; }
    }
}
