using Content.Shared.SS220.CCVars;
using Content.Shared.SS220.TTS;
using Content.Shared.SS220.TTS.Systems;
using Robust.Shared.Configuration;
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
        private const string CacheVersion = "v3";

        private string _apiUrl = string.Empty;

        private readonly HttpClient _httpClient = CreateHttpClient();

        private readonly TtsDiskCache _diskCache;

        protected override string SawmillName => "ntts_handler";

        protected override TtsProvider Provider => TtsProvider.NTTS;

        public TtsNTTSHandler(TtsSystem ttsSystem, IConfigurationManager cfg) : base(ttsSystem, cfg)
        {
            _httpClient.Timeout = Timeout.InfiniteTimeSpan;
            _diskCache = new TtsDiskCache(ttsSystem._resources, cfg, Log);
            ConfigurationManager.OnValueChanged(CCVars220.TtsNTTSApiUrl, v => _apiUrl = v, true);
            ConfigurationManager.OnValueChanged(CCVars220.TtsNTTSApiToken, v =>
            {
                _httpClient.DefaultRequestHeaders.Authorization = string.IsNullOrEmpty(v)
                    ? null
                    : new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", v);
            }, true);
            ConfigurationManager.OnValueChanged(CCVars220.TtsNTTSMaxCache, v => Cache.Limit = v, true);
        }

        public override async Task<TtsResponse.Reference?> ConvertTextToSpeech(string text, string speaker, TtsKind kind)
        {
            ObserveWanted();

            var address = _apiUrl;
            if (string.IsNullOrWhiteSpace(address))
                return null;

            // Say, whisper and preview use the same neutral output. Radio,
            // announcement and telepathy may apply different provider/local effects.
            var effectKind = kind is TtsKind.VoiceTest or TtsKind.Whisper ? TtsKind.Say : kind;
            var processingMode = TtsSystem._useFFMpegProcessing ? "ff1" : "ff0";
            var key = TtsCache.Key(CacheVersion, address, TtsSystem.LocalNttsCatalogRevision ?? "",
                processingMode, effectKind.ToString(), speaker, text);
            return await Cache.GetOrGenerate(key,
                response => LoadOrGenerateAsync(key, address, text, speaker, effectKind, response), ObserveReused);
        }

        private async Task<bool> LoadOrGenerateAsync(TtsCacheKey cacheKey, string address, string text, string speaker, TtsKind kind, TtsResponse response)
        {
            var generation = _diskCache.Generation;
            if (_diskCache.Available && await Task.Run(() => _diskCache.TryLoad(cacheKey, response)))
            {
                ObserveReused();
                Log.Debug($"Use disk cached sound for '{text}' speech by '{speaker}' speaker");
                return true;
            }

            var isSuccess = await StartRequest(address, text, speaker, kind, response);
            if (isSuccess && _diskCache.Available)
                await Task.Run(() => _diskCache.Save(cacheKey, response.Value.Buffer, response.Value.Length, generation));

            return isSuccess;
        }

        public override void ClearCache()
        {
            base.ClearCache();
            _diskCache.Clear();
        }

        private async Task<bool> StartRequest(string address, string text, string speaker, TtsKind kind, TtsResponse response)
        {
            Log.Verbose($"Generate new sound for '{text}' speech by '{speaker}' speaker with kind '{kind}'");

            var reqTime = DateTime.UtcNow;
            try
            {
                var localXtts = IsHttpEndpoint(address, out var endpoint) && endpoint.IsLoopback &&
                    endpoint.AbsolutePath.TrimEnd('/') == "/tts";
                var timeoutMultiplier = localXtts ? Math.Clamp(Math.Ceiling(text.Length / 150d), 1d, 12d) : 1d;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(TtsSystem._requestTimeout * timeoutMultiplier));

                var query = new NameValueCollection
                {
                    { "speaker", speaker },
                    { "text", text },
                    { "ext", AudioFileExtension }
                };

                if (!TtsSystem._useFFMpegProcessing && kind == TtsKind.Radio)
                    query.Add("effect", "radio");
                else if (kind == TtsKind.Announce || (!TtsSystem._useFFMpegProcessing && kind == TtsKind.Telepathy))
                    query.Add("effect", "announce");

                var requestUrl = address + ToQueryString(query);
                var usePost = localXtts && (requestUrl.Length > 4096 || text.Length > 2000);
                using var httpRequest = usePost
                    ? new HttpRequestMessage(HttpMethod.Post, address)
                    {
                        Content = new FormUrlEncodedContent(System.Linq.Enumerable.Select(query.AllKeys,
                            key => new KeyValuePair<string, string>(key!, query[key!]!)))
                    }
                    : new HttpRequestMessage(HttpMethod.Get, requestUrl);
                using var httpResponse = await _httpClient.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cts.Token);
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

                if (httpResponse.Content.Headers.ContentLength > TtsDiskCache.MaxClipBytes)
                    return false;

                using var source = await httpResponse.Content.ReadAsStreamAsync(cts.Token);
                var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(16 * 1024);
                try
                {
                    int count;
                    while ((count = await source.ReadAsync(buffer.AsMemory(), cts.Token)) > 0)
                    {
                        if (memoryStream.Length + count > TtsDiskCache.MaxClipBytes)
                            return false;
                        memoryStream.Write(buffer, 0, count);
                    }
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                }

                if (memoryStream.Length is <= 0 or > TtsDiskCache.MaxClipBytes)
                {
                    Log.Error("TTS request returned invalid audio size");
                    ObserveRequest("empty_audio", reqTime);
                    return false;
                }

                memoryStream.Position = 0;
                using var effectStream = await TtsSystem.AddFFMpegEffect(memoryStream, kind, Provider);
                var streamToRead = effectStream ?? memoryStream;

                if (streamToRead.Length is <= 0 or > TtsDiskCache.MaxClipBytes)
                    return false;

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
