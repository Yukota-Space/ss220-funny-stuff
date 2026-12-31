// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt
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
    private void InitializeDerp()
    {
        RegisterProviderHandler(TtsProvider.Derp, new TtsDerpHandler(this, _cfg));
    }

    private sealed class TtsDerpHandler : TtsProviderHandler
    {
        private string _apiUrl = string.Empty;

        private readonly HttpClient _httpClient = CreateHttpClient();

        protected override string SawmillName => "derp_handler";

        protected override TtsProvider Provider => TtsProvider.Derp;

        public override int MaxMessageChars => 400;

        public TtsDerpHandler(TtsSystem ttsSystem, IConfigurationManager cfg) : base(ttsSystem, cfg)
        {
            ConfigurationManager.OnValueChanged(CCVars220.TtsDerpApiUrl, v => _apiUrl = v, true);
            ConfigurationManager.OnValueChanged(CCVars220.TtsDerpApiToken, v =>
            {
                _httpClient.DefaultRequestHeaders.Authorization = string.IsNullOrEmpty(v)
                    ? null
                    : new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", v);
            }, true);
            ConfigurationManager.OnValueChanged(CCVars220.TtsDerpMaxCache, v => Cache.Limit = v, true);
        }

        public override async Task<TtsResponse.Reference?> ConvertTextToSpeech(string text, string speaker, TtsKind kind)
        {
            if (string.IsNullOrEmpty(_apiUrl))
                return null;

            ObserveWanted();

            var cacheKey = TtsCache.Key(_apiUrl, speaker, kind.ToString(), text);
            return await Cache.GetOrGenerate(cacheKey, response => StartRequest(text, speaker, kind, response), ObserveReused);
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
