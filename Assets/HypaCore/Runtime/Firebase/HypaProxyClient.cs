using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
#if UNITY_WEBGL && !UNITY_EDITOR
using UnityEngine.Networking;
#endif

namespace HypaCore.Hybrid
{
    /// <summary>
    /// The Hypa proxy's client (docs/contracts.md, section 6): Cloud Functions that hold the Hypa key and call Hypa for the app.
    /// Every call carries the player's Firebase ID token and App Check token; tokens are fetched per call and never logged.
    /// No Hypa key ever reaches the client. Failures throw <see cref="HypaProxyException"/> with the contract's error code.
    /// </summary>
    public sealed class HypaProxyClient
    {
#if !UNITY_WEBGL || UNITY_EDITOR
        static readonly HttpClient SharedHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
#endif
        static readonly JsonSerializerSettings Json = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };

        readonly string _baseUrl;
        readonly IHypaAuth _auth;
#if !UNITY_WEBGL || UNITY_EDITOR
        readonly HttpClient _http;
#endif

        /// <param name="baseUrl">The functions' origin, e.g. https://REGION-PROJECT.cloudfunctions.net or the Hosting rewrite origin.</param>
        public HypaProxyClient(string baseUrl, IHypaAuth auth, HttpMessageHandler handler = null)
        {
            if (string.IsNullOrEmpty(baseUrl)) throw new ArgumentException("The Hypa proxy URL is not configured.", nameof(baseUrl));
            _baseUrl = baseUrl.TrimEnd('/');
            _auth = auth ?? throw new ArgumentNullException(nameof(auth));
#if !UNITY_WEBGL || UNITY_EDITOR
            _http = handler != null ? new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) } : SharedHttp;
#endif
        }

        /// <summary>The proxy from the app's configuration (<see cref="HypaConfig.BaseUrl"/>) and the current account.</summary>
        public static HypaProxyClient FromConfig() => new HypaProxyClient(HypaConfig.Current.BaseUrl, HybridServices.Current.Auth);

        public Task<TtsResponse> TtsAsync(TtsRequest body, CancellationToken ct) => PostAsync<TtsResponse>(ProxyApi.Tts, body, ct);
        public Task<AsrResponse> AsrAsync(AsrRequest body, CancellationToken ct) => PostAsync<AsrResponse>(ProxyApi.Asr, body, ct);
        public Task<ChatResponse> ChatAsync(ChatRequest body, CancellationToken ct) => PostAsync<ChatResponse>(ProxyApi.Chat, body, ct);
        public Task<TranslateResponse> TranslateAsync(TranslateRequest body, CancellationToken ct) => PostAsync<TranslateResponse>(ProxyApi.Translate, body, ct);

        async Task<T> PostAsync<T>(string path, object body, CancellationToken ct)
        {
            string idToken, appCheck;
            try
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                idToken = await _auth.IdTokenAsync();
                appCheck = await _auth.AppCheckTokenAsync();
#else
                idToken = await _auth.IdTokenAsync().ConfigureAwait(false);
                appCheck = await _auth.AppCheckTokenAsync().ConfigureAwait(false);
#endif
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                throw new HypaProxyException(ProxyApi.ErrorUnauthenticated, "Not signed in: " + e.Message, 0);
            }
#if UNITY_WEBGL && !UNITY_EDITOR
            return await PostWebGlAsync<T>(path, idToken, appCheck, body, ct);
#else
            using (var req = new HttpRequestMessage(HttpMethod.Post, _baseUrl + path))
            {
                req.Headers.TryAddWithoutValidation(ProxyApi.AuthorizationHeader, "Bearer " + idToken);
                req.Headers.TryAddWithoutValidation(ProxyApi.AppCheckHeader, appCheck);
                req.Content = new StringContent(JsonConvert.SerializeObject(body, Json), Encoding.UTF8, "application/json");
                HttpResponseMessage res;
                try { res = await _http.SendAsync(req, ct).ConfigureAwait(false); }
                catch (HttpRequestException e) { throw new HypaProxyException(ProxyApi.ErrorUpstream, "The proxy could not be reached: " + e.Message, 0); }
                using (res)
                {
                    var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!res.IsSuccessStatusCode) throw HypaProxyException.FromResponse((int)res.StatusCode, text);
                    try { return JsonConvert.DeserializeObject<T>(text); }
                    catch (JsonException) { throw new HypaProxyException(ProxyApi.ErrorUpstream, path + ": the proxy's answer was not JSON.", (int)res.StatusCode); }
                }
            }
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        async Task<T> PostWebGlAsync<T>(string path, string idToken, string appCheck, object body, CancellationToken ct)
        {
            var payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body, Json));
            using (var req = new UnityWebRequest(_baseUrl + path, UnityWebRequest.kHttpVerbPOST))
            {
                req.uploadHandler = new UploadHandlerRaw(payload);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.timeout = 60;
                req.SetRequestHeader("Content-Type", "application/json");
                req.SetRequestHeader(ProxyApi.AuthorizationHeader, "Bearer " + idToken);
                req.SetRequestHeader(ProxyApi.AppCheckHeader, appCheck);

                var op = req.SendWebRequest();
                while (!op.isDone)
                {
                    if (ct.IsCancellationRequested)
                    {
                        req.Abort();
                        ct.ThrowIfCancellationRequested();
                    }
                    await Task.Yield();
                }

                var status = (int)req.responseCode;
                var text = req.downloadHandler?.text ?? "";
                if (req.result == UnityWebRequest.Result.ConnectionError || (req.result != UnityWebRequest.Result.Success && status <= 0))
                    throw new HypaProxyException(ProxyApi.ErrorUpstream, "The proxy could not be reached: " + req.error, 0);
                if (req.result != UnityWebRequest.Result.Success || status < 200 || status >= 300)
                    throw HypaProxyException.FromResponse(status, text);

                try { return JsonConvert.DeserializeObject<T>(text); }
                catch (JsonException) { throw new HypaProxyException(ProxyApi.ErrorUpstream, path + ": the proxy's answer was not JSON.", status); }
            }
        }
#endif
    }

    /// <summary>A proxy failure. <see cref="Code"/> is one of the <c>ProxyApi.Error*</c> codes.</summary>
    public sealed class HypaProxyException : Exception
    {
        public string Code { get; }
        public int Status { get; }
        /// <summary>The error's details, when the proxy sent them: <c>scope</c> for quota, <c>reason</c> for upstream.</summary>
        public ProxyErrorBody Details { get; }

        public HypaProxyException(string code, string message, int status, ProxyErrorBody details = null) : base(message)
        {
            Code = code; Status = status; Details = details;
        }

        /// <summary>Reads <c>{ "error": { "code", "message", ... } }</c>; anything else is an upstream failure.</summary>
        public static HypaProxyException FromResponse(int status, string body)
        {
            try
            {
                var error = JObject.Parse(body)["error"]?.ToObject<ProxyErrorBody>();
                if (!string.IsNullOrEmpty(error?.code)) return new HypaProxyException(error.code, error.message ?? error.code, status, error);
            }
            catch (JsonException) { }
            return new HypaProxyException(status == 401 ? ProxyApi.ErrorUnauthenticated : ProxyApi.ErrorUpstream, "The proxy answered " + status + ".", status);
        }

        /// <summary>Worth offering a retry: the proxy's own answer when it gave one, otherwise any upstream failure.</summary>
        public bool Retryable => Details?.retryable ?? Code == ProxyApi.ErrorUpstream;

        /// <summary>Seconds to wait before trying again (quota), or null.</summary>
        public int? RetryAfterSeconds => Details?.retryAfterSeconds;

        /// <summary>Converts this proxy failure to a <see cref="HypaException"/> so callers using <see cref="HypaErrorKind"/> handle it uniformly.</summary>
        public HypaException ToHypaException()
        {
            HypaErrorKind kind;
            switch (Code)
            {
                case ProxyApi.ErrorUnauthenticated:
                case ProxyApi.ErrorAppCheck:
                    kind = HypaErrorKind.Unauthorized;
                    break;
                case ProxyApi.ErrorQuota:
                    kind = Details?.scope == "provider_balance" ? HypaErrorKind.InsufficientBalance : HypaErrorKind.RateLimited;
                    break;
                case ProxyApi.ErrorBadRequest:
                case ProxyApi.ErrorTooLarge:
                case ProxyApi.ErrorNotFound:
                case ProxyApi.ErrorMethodNotAllowed:
                    kind = HypaErrorKind.BadRequest;
                    break;
                case ProxyApi.ErrorUpstream:
                    switch (Details?.reason)
                    {
                        case "timeout": kind = HypaErrorKind.Timeout; break;
                        case "unavailable": kind = HypaErrorKind.Unavailable; break;
                        case "tool_error": kind = HypaErrorKind.ToolError; break;
                        case "rejected": kind = HypaErrorKind.BadRequest; break;
                        case "invalid_response": kind = HypaErrorKind.InvalidResponse; break;
                        default:
                            if (Status == 0) kind = HypaErrorKind.Offline;
                            else if (Status == 504) kind = HypaErrorKind.Timeout;
                            else if (Status == 503) kind = HypaErrorKind.Unavailable;
                            else kind = HypaErrorKind.Server;
                            break;
                    }
                    break;
                case ProxyApi.ErrorInternal:
                    kind = HypaErrorKind.Server;
                    break;
                default:
                    kind = Status == 0 ? HypaErrorKind.Offline : Status >= 500 ? HypaErrorKind.Server : HypaErrorKind.BadRequest;
                    break;
            }
            return new HypaException(kind, Message, Status, Code, this);
        }
    }
}
