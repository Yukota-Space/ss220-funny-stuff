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
    private Uri? _catalogAddress;
    private int _catalogRevision;
    private float _catalogRemaining;
    private bool _catalogLoading;
    private string[]? _sileroCatalog;

    private void InitializeCatalog()
    {
        Subs.CVar(_cfg, CCVars220.TtsSileroApiUrl, OnSileroEndpointChanged, true);
    }

    private void OnSileroEndpointChanged(string url)
    {
        ++_catalogRevision;
        _catalogAddress = null;
        _catalogRemaining = 0f;
        _catalogLoading = false;
        PublishSileroCatalog(null);

        // The bundled inference service exposes this optional route. Hosted providers
        // continue to use their voice prototypes.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || !address.IsLoopback
            || address.Scheme is not ("http" or "https"))
            return;

        var directory = address.AbsolutePath.TrimEnd('/') + "/";
        _catalogAddress = new UriBuilder(address) { Path = directory + "voices", Query = string.Empty }.Uri;
    }

    private void UpdateCatalog(float frameTime)
    {
        if (_catalogAddress == null || _catalogLoading || !IsProviderEnabled(TtsProvider.Silero))
            return;

        _catalogRemaining -= frameTime;
        if (_catalogRemaining > 0f)
            return;

        _catalogLoading = true;
        _ = FetchSileroCatalog(_catalogAddress, _catalogRevision);
    }

    private async Task FetchSileroCatalog(Uri address, int revision)
    {
        string[]? speakers = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var response = await _catalogClient.GetFromJsonAsync<SileroCatalog>(address, timeout.Token);
            speakers = response?.Voices?.Where(speaker => !string.IsNullOrWhiteSpace(speaker) &&
                    speaker.Length <= 96 && !speaker.Any(char.IsControl))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(2048).ToArray();
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException or ObjectDisposedException)
        {
            Log.Debug("The configured local Silero endpoint did not expose a voice catalog.");
        }

        _catalogTasks.RunOnMainThread(() =>
        {
            if (revision != _catalogRevision)
                return;

            _catalogLoading = false;
            _catalogRemaining = speakers == null ? 16f : 90f;
            if (speakers != null)
                PublishSileroCatalog(speakers);
        });
    }

    private void PublishSileroCatalog(string[]? speakers)
    {
        if (speakers == null ? _sileroCatalog == null : _sileroCatalog?.SequenceEqual(speakers) == true)
            return;

        _sileroCatalog = speakers;
        SetSileroCatalog(speakers);
        foreach (var session in _playerManager.Sessions)
            SendSileroCatalog(session);
    }

    private void SendSileroCatalog(ICommonSession session)
    {
        if (session.Channel.IsConnected)
            RaiseNetworkEvent(new TtsVoiceCatalogEvent(_sileroCatalog), session.Channel);
    }

    private sealed class SileroCatalog
    {
        [JsonPropertyName("voices")]
        public string[]? Voices { get; set; }
    }
}

