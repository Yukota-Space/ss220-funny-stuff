using Content.Shared.SS220.CCVars;
using Content.Shared.SS220.TTS;
using Content.Shared.SS220.TTS.Systems;
using Robust.Shared.Configuration;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Content.Server.SS220.TTS;

public partial class TtsSystem
{
    private void InitializeNTTS()
    {
        RegisterProviderHandler(TtsProvider.NTTS, new TtsNTTSHandler(this, _cfg));
    }

    private sealed class TtsNTTSHandler : TtsProviderHandler
    {
        private const string CacheVersion = "v2";

        private string _apiUrl = string.Empty;

        private readonly HttpClient _httpClient = CreateHttpClient();

        private readonly ConcurrentDictionary<TtsCacheKey, TtsResponse> _responsesInProgress = new();
        private readonly object _inProgressLock = new();
        private readonly TtsDiskCache _diskCache;

        protected override string SawmillName => "ntts_handler";

        protected override TtsProvider Provider => TtsProvider.NTTS;

        public TtsNTTSHandler(TtsSystem ttsSystem, IConfigurationManager cfg) : base(ttsSystem, cfg)
        {
            _diskCache = new TtsDiskCache(ttsSystem._resources, cfg, Log);
            ConfigurationManager.OnValueChanged(CCVars220.TtsNTTSApiUrl, v => _apiUrl = v, true);
            ConfigurationManager.OnValueChanged(CCVars220.TtsNTTSApiToken, v =>
            {
                _httpClient.DefaultRequestHeaders.Authorization = string.IsNullOrEmpty(v)
                    ? null
                    : new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", v);
            }, true);
            ConfigurationManager.OnValueChanged(CCVars220.TtsNTTSMaxCache, v =>
            {
                Cache.Limit = v;
                Cache.Trim();
            }, true);
        }

        public override async Task<TtsResponse.Reference?> ConvertTextToSpeech(string text, string speaker, TtsKind kind)
        {
            ObserveWanted();

            var processingMode = TtsSystem._useFFMpegProcessing ? "ff1" : "ff0";
            var cacheKey = new TtsCacheKey(string.Join('\u001F', CacheVersion, processingMode, ((int) kind).ToString(), speaker, text));

            if (Cache.TryGet(cacheKey, out var data))
            {
                ObserveReused();
                Log.Debug($"Use cached sound for '{text}' speech by '{speaker}' speaker");
                return data.Value.GetReference();
            }

            TtsResponse response;
            bool isOwner;
            lock (_inProgressLock)
            {
                if (!_responsesInProgress.TryGetValue(cacheKey, out response!))
                {
                    response = TtsResponseManager.Rent();
                    response.Task = LoadOrGenerateAsync(cacheKey, text, speaker, kind, response);
                    _responsesInProgress[cacheKey] = response;
                    isOwner = true;
                }
                else
                {
                    isOwner = false;
                }
            }

            bool isSuccess;
            using (var pendingReference = response.GetReference())
            {
                try
                {
                    isSuccess = await response.Task!;
                    if (isSuccess)
                        Cache.Cache(cacheKey, response);
                }
                finally
                {
                    if (isOwner)
                    {
                        lock (_inProgressLock)
                        {
                            if (_responsesInProgress.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, response))
                                _responsesInProgress.TryRemove(cacheKey, out _);
                        }
                    }
                }
            }

            return isSuccess ? response.GetReference() : null;
        }

        private async Task<bool> LoadOrGenerateAsync(TtsCacheKey cacheKey, string text, string speaker, TtsKind kind, TtsResponse response)
        {
            if (_diskCache.TryLoad(cacheKey, response))
            {
                ObserveReused();
                Log.Debug($"Use disk cached sound for '{text}' speech by '{speaker}' speaker");
                return true;
            }

            if (string.IsNullOrEmpty(_apiUrl))
                return false;

            var isSuccess = await StartRequest(text, speaker, kind, response);
            if (isSuccess)
                _diskCache.Save(cacheKey, response.Value.Buffer, response.Value.Length);

            return isSuccess;
        }

        public override void ClearCache()
        {
            base.ClearCache();
            _diskCache.Clear();
        }

        private async Task<bool> StartRequest(string text, string speaker, TtsKind kind, TtsResponse response)
        {
            Log.Verbose($"Generate new sound for '{text}' speech by '{speaker}' speaker with kind '{kind}'");

            var reqTime = DateTime.UtcNow;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(TtsSystem._requestTimeout));

                var requestUrl = $"{_apiUrl}" + ToQueryString(new NameValueCollection() {
                        { "speaker", speaker },
                        { "text", text },
                        { "ext", AudioFileExtension }
                    });

                if (!TtsSystem._useFFMpegProcessing && kind == TtsKind.Radio)
                {
                    requestUrl += "&effect=radio";
                }

                if (kind == TtsKind.Announce)
                {
                    requestUrl += "&effect=announce";
                }

                if (!TtsSystem._useFFMpegProcessing && kind == TtsKind.Telepathy)
                {
                    requestUrl += "&effect=announce";
                }

                using var httpRequest = new HttpRequestMessage(HttpMethod.Get, requestUrl);
                using var httpResponse = await _httpClient.SendAsync(httpRequest, cts.Token);
                if (!httpResponse.IsSuccessStatusCode)
                {
                    if (httpResponse.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        Log.Warning("TTS request was rate limited");
                        ObserveRequest("rate_limited", reqTime);
                        return false;
                    }

                    Log.Error($"TTS request returned bad status code: {httpResponse.StatusCode}");
                    ObserveRequest("bad_status", reqTime);
                    return false;
                }

                using var memoryStream = TtsSystem._memoryStreamPool.GetStream("TtsStream", 1024 * 64);

                memoryStream.Position = 0;
                memoryStream.SetLength(0);

                await httpResponse.Content.CopyToAsync(memoryStream, cts.Token);

                if (memoryStream.Length == 0)
                {
                    Log.Error("TTS request returned empty audio");
                    ObserveRequest("empty_audio", reqTime);
                    return false;
                }

                memoryStream.Position = 0;
                using var effectStream = await TtsSystem.AddFFMpegEffect(memoryStream, kind, Provider);
                var streamToRead = effectStream ?? memoryStream;

                streamToRead.Position = 0;
                TtsResponseManager.AllocBuffer(response, (int)streamToRead.Length);
                streamToRead.ReadExactly(response.Value.Buffer, 0, response.Value.Length);

                Log.Verbose($"Generated new sound for '{text}' speech by '{speaker}' speaker with kind '{kind}' ({response.Value.Length} bytes)");
                ObserveRequest("success", reqTime);
                return true;
            }
            catch (TaskCanceledException)
            {
                ObserveRequest("timeout", reqTime);
                Log.Error($"Timeout of request generation new audio for '{text}' speech by '{speaker}' speaker");
                return false;
            }
            catch (Exception e)
            {
                ObserveRequest("error", reqTime);
                Log.Error($"Failed of request generation new sound for '{text}' speech by '{speaker}' speaker\n{e}");
                return false;
            }
        }
    }
}
