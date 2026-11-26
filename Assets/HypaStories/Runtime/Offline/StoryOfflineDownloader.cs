using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HypaCore;
using HypaCore.Hybrid;

namespace HypaStories
{
    /// <summary>
    /// Persistence sink for downloaded story voice lines. Plugs into HypaCore's <c>IOfflineAudioStore</c>.
    /// </summary>
    public interface IOfflineLineSink
    {
        Task<bool> HasLineAsync(string storyId, string lang, string lineId, string textHash, string model, string voice, CancellationToken ct);
        Task SaveLineAsync(string storyId, string lang, string lineId, string textHash, string model, string voice, byte[] audioBytes, string mime, CancellationToken ct);
        Task MarkCompleteAsync(string storyId, string lang, string model, string voice, int lineCount, CancellationToken ct);
        Task<(bool complete, string model, string voice)> GetStatusAsync(string storyId, string lang, CancellationToken ct);
    }

    /// <summary>
    /// TTS transport for offline story downloads: synthesizes a line via the Hypa proxy and downloads signed audio URLs when not inline.
    /// </summary>
    public interface IOfflineTtsClient
    {
        Task<TtsResponse> TtsAsync(TtsRequest request, CancellationToken ct);
        Task<byte[]> DownloadAudioAsync(string audioUrl, CancellationToken ct);
    }

    /// <summary>
    /// Default <see cref="IOfflineTtsClient"/> backed by <see cref="HypaProxyClient"/> and <see cref="HypaHttp"/>.
    /// Never holds or sends a Hypa API key.
    /// </summary>
    public sealed class ProxyOfflineTtsClient : IOfflineTtsClient
    {
        readonly Func<HypaProxyClient> _factory;
        HypaProxyClient _client;

        public ProxyOfflineTtsClient(HypaProxyClient client)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
        }

        public ProxyOfflineTtsClient(Func<HypaProxyClient> factory = null)
        {
            _factory = factory ?? HypaProxyClient.FromConfig;
        }

        HypaProxyClient Client => _client ?? (_client = _factory());

        public Task<TtsResponse> TtsAsync(TtsRequest request, CancellationToken ct)
            => Client.TtsAsync(request, ct);

        public Task<byte[]> DownloadAudioAsync(string audioUrl, CancellationToken ct)
            => HypaHttp.GetBytesAsync(audioUrl, ct);
    }

    public enum OfflineDownloadStatus
    {
        NotDownloaded,
        Downloading,
        Downloaded,
        Failed,
    }

    public readonly struct OfflineDownloadState
    {
        public readonly OfflineDownloadStatus Status;
        public readonly float Progress;
        public readonly int CompletedLines;
        public readonly int TotalLines;
        public readonly string Error;

        public OfflineDownloadState(OfflineDownloadStatus status, float progress = 0f, int completedLines = 0, int totalLines = 0, string error = null)
        {
            Status = status;
            Progress = progress < 0f ? 0f : (progress > 1f ? 1f : progress);
            CompletedLines = completedLines;
            TotalLines = totalLines;
            Error = error;
        }

        public static OfflineDownloadState NotDownloaded => new OfflineDownloadState(OfflineDownloadStatus.NotDownloaded);
        public static OfflineDownloadState Downloading(int completed, int total)
            => new OfflineDownloadState(OfflineDownloadStatus.Downloading, total > 0 ? (float)completed / total : 0f, completed, total);
        public static OfflineDownloadState Downloaded(int total = 0)
            => new OfflineDownloadState(OfflineDownloadStatus.Downloaded, 1f, total, total);
        public static OfflineDownloadState Failed(string error, int completed = 0, int total = 0)
            => new OfflineDownloadState(OfflineDownloadStatus.Failed, total > 0 ? (float)completed / total : 0f, completed, total, error);
    }

    /// <summary>
    /// Downloads every narration line of a story for a chosen language so it can be played offline with a consistent voice.
    /// Locks the voice (<c>route.model</c> + <c>route.voice</c>) on the first synthesized line and requests that voice for all
    /// subsequent lines. If the locked voice changes from a previous manifest, all lines are re-downloaded under the new voice.
    /// </summary>
    public sealed class StoryOfflineDownloader
    {
        readonly IOfflineLineSink _sink;
        readonly IOfflineTtsClient _tts;
        readonly object _gate = new object();
        readonly Dictionary<string, OfflineDownloadState> _states = new Dictionary<string, OfflineDownloadState>();
        readonly Dictionary<string, InFlight> _inFlight = new Dictionary<string, InFlight>();

        sealed class InFlight
        {
            public CancellationTokenSource Cts;
            public Task<OfflineDownloadState> Task;
        }

        sealed class LineItem
        {
            public string LineId;
            public string Text;
            public string TextHash;
        }

        /// <summary>
        /// When true, sends <c>inline = true</c> on TTS requests so the proxy returns <c>audioBase64</c> instead of a third-party URL.
        /// Defaults to true on WebGL builds.
        /// </summary>
        public bool PreferInline { get; set; } =
#if UNITY_WEBGL && !UNITY_EDITOR
            true;
#else
            false;
#endif

        /// <summary>Raised whenever a <c>(storyId, langCode)</c> download state changes.</summary>
        public event Action<string, string, OfflineDownloadState> StateChanged;

        public StoryOfflineDownloader(IOfflineLineSink sink, IOfflineTtsClient tts = null)
        {
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _tts = tts ?? new ProxyOfflineTtsClient();
        }

        static string Key(string storyId, string langCode) => (storyId ?? "") + "|" + (langCode ?? "");

        /// <summary>Returns the last known state for <c>(storyId, langCode)</c>.</summary>
        public OfflineDownloadState GetState(string storyId, string langCode)
        {
            lock (_gate)
            {
                return _states.TryGetValue(Key(storyId, langCode), out var state)
                    ? state
                    : OfflineDownloadState.NotDownloaded;
            }
        }

        /// <summary>
        /// Queries the storage sink for <c>(storyId, langCode)</c> and updates the cached state unless a download is currently in flight.
        /// </summary>
        public async Task<OfflineDownloadState> RefreshStatusAsync(string storyId, string langCode, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(storyId) || string.IsNullOrEmpty(langCode))
                return OfflineDownloadState.NotDownloaded;

            var key = Key(storyId, langCode);
            lock (_gate)
            {
                if (_inFlight.ContainsKey(key))
                    return _states.TryGetValue(key, out var active) ? active : OfflineDownloadState.Downloading(0, 0);
            }

            var status = await _sink.GetStatusAsync(storyId, langCode, ct);
            var next = status.complete ? OfflineDownloadState.Downloaded() : OfflineDownloadState.NotDownloaded;

            lock (_gate)
            {
                if (_inFlight.ContainsKey(key))
                    return _states.TryGetValue(key, out var active) ? active : next;
            }

            SetState(storyId, langCode, next);
            return next;
        }

        /// <summary>
        /// Starts downloading all narration lines for <paramref name="story"/> in <paramref name="language"/>.
        /// If a download for the same <c>(story.Id, language.Code)</c> is already in progress, returns the existing task.
        /// </summary>
        public Task<OfflineDownloadState> DownloadAsync(StoryInfo story, StoryLanguage language, CancellationToken ct = default)
        {
            if (story == null) throw new ArgumentNullException(nameof(story));
            if (language == null) throw new ArgumentNullException(nameof(language));

            var key = Key(story.Id, language.Code);
            lock (_gate)
            {
                if (_inFlight.TryGetValue(key, out var existing))
                    return existing.Task;

                var linked = ct.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                    : new CancellationTokenSource();
                var entry = new InFlight { Cts = linked };
                _inFlight[key] = entry;
                entry.Task = RunDownloadAsync(story, language, key, linked);
                return entry.Task;
            }
        }

        /// <summary>Cancels an in-flight download for <c>(storyId, langCode)</c>, if any.</summary>
        public void Cancel(string storyId, string langCode)
        {
            InFlight entry;
            lock (_gate)
            {
                _inFlight.TryGetValue(Key(storyId, langCode), out entry);
            }
            if (entry != null)
            {
                try { entry.Cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        /// <summary>Cancels all in-flight downloads.</summary>
        public void CancelAll()
        {
            List<InFlight> active;
            lock (_gate)
            {
                active = new List<InFlight>(_inFlight.Values);
            }
            foreach (var entry in active)
            {
                try { entry.Cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        async Task<OfflineDownloadState> RunDownloadAsync(StoryInfo story, StoryLanguage language, string key, CancellationTokenSource cts)
        {
            var ct = cts.Token;
            var storyId = story.Id;
            var langCode = language.Code;
            var lines = CollectLines(story, langCode);
            var total = lines.Count;

            if (total == 0)
            {
                var emptyDone = OfflineDownloadState.Downloaded(0);
                RemoveInFlight(key, cts);
                SetState(storyId, langCode, emptyDone);
                return emptyDone;
            }

            SetState(storyId, langCode, OfflineDownloadState.Downloading(0, total));

            try
            {
                var prev = await _sink.GetStatusAsync(storyId, langCode, ct);
                var prevModel = prev.model ?? "";
                var prevVoice = prev.voice ?? "";
                var hasPrevVoice = !string.IsNullOrEmpty(prevModel) && !string.IsNullOrEmpty(prevVoice);

                var preferred = story.VoicesFor(langCode) ?? Array.Empty<VoiceOption>();
                var prevMatchesPreferred = hasPrevVoice && (preferred.Length == 0 || MatchesAny(preferred, prevModel, prevVoice));

                string lockedModel = prevMatchesPreferred ? prevModel : null;
                string lockedVoice = prevMatchesPreferred ? prevVoice : null;

                var completed = 0;
                var voiceChanged = false;

                for (var i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var line = lines[i];

                    if (!string.IsNullOrEmpty(lockedModel) && !string.IsNullOrEmpty(lockedVoice))
                    {
                        if (await _sink.HasLineAsync(storyId, langCode, line.LineId, line.TextHash, lockedModel, lockedVoice, ct))
                        {
                            completed++;
                            SetState(storyId, langCode, OfflineDownloadState.Downloading(completed, total));
                            continue;
                        }
                    }

                    var synth = await SynthesizeLineAsync(line.Text, langCode, preferred, lockedModel, lockedVoice, ct);
                    var actualModel = synth.model;
                    var actualVoice = synth.voice;

                    if (string.IsNullOrEmpty(lockedModel) && string.IsNullOrEmpty(lockedVoice))
                    {
                        lockedModel = actualModel;
                        lockedVoice = actualVoice;
                        if (hasPrevVoice && !VoiceEquals(lockedModel, lockedVoice, prevModel, prevVoice))
                            voiceChanged = true;
                    }
                    else if (!string.IsNullOrEmpty(actualModel) && !string.IsNullOrEmpty(actualVoice)
                             && !VoiceEquals(actualModel, actualVoice, lockedModel, lockedVoice))
                    {
                        // The locked voice changed mid-download or from a previous manifest: switch to the new voice
                        // and re-download all earlier lines so the entire story uses one consistent voice.
                        lockedModel = actualModel;
                        lockedVoice = actualVoice;
                        voiceChanged = true;
                    }

                    await _sink.SaveLineAsync(storyId, langCode, line.LineId, line.TextHash, lockedModel, lockedVoice, synth.bytes, synth.mime, ct);

                    if (voiceChanged && i > 0)
                    {
                        // Re-download any lines 0..i-1 that were skipped under the previous voice.
                        voiceChanged = false;
                        completed = 1; // line i is already saved under the new voice
                        SetState(storyId, langCode, OfflineDownloadState.Downloading(completed, total));

                        for (var j = 0; j < i; j++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var prevLine = lines[j];
                            if (!await _sink.HasLineAsync(storyId, langCode, prevLine.LineId, prevLine.TextHash, lockedModel, lockedVoice, ct))
                            {
                                var redownload = await SynthesizeLineAsync(prevLine.Text, langCode, preferred, lockedModel, lockedVoice, ct);
                                await _sink.SaveLineAsync(storyId, langCode, prevLine.LineId, prevLine.TextHash, lockedModel, lockedVoice, redownload.bytes, redownload.mime, ct);
                            }
                            completed++;
                            SetState(storyId, langCode, OfflineDownloadState.Downloading(completed, total));
                        }
                        continue;
                    }

                    completed++;
                    SetState(storyId, langCode, OfflineDownloadState.Downloading(completed, total));
                }

                ct.ThrowIfCancellationRequested();
                await _sink.MarkCompleteAsync(storyId, langCode, lockedModel ?? "", lockedVoice ?? "", total, ct);

                var done = OfflineDownloadState.Downloaded(total);
                RemoveInFlight(key, cts);
                SetState(storyId, langCode, done);
                return done;
            }
            catch (OperationCanceledException)
            {
                var status = OfflineDownloadState.NotDownloaded;
                try
                {
                    var existing = await _sink.GetStatusAsync(storyId, langCode, CancellationToken.None);
                    if (existing.complete) status = OfflineDownloadState.Downloaded(total);
                }
                catch { }
                RemoveInFlight(key, cts);
                SetState(storyId, langCode, status);
                throw;
            }
            catch (Exception ex)
            {
                var failed = OfflineDownloadState.Failed(ex.Message, 0, total);
                RemoveInFlight(key, cts);
                SetState(storyId, langCode, failed);
                return failed;
            }
        }

        async Task<(byte[] bytes, string mime, string model, string voice)> SynthesizeLineAsync(
            string text, string langCode, VoiceOption[] preferred, string lockedModel, string lockedVoice, CancellationToken ct)
        {
            TtsResponse response = null;

            if (!string.IsNullOrEmpty(lockedModel) || !string.IsNullOrEmpty(lockedVoice))
            {
                response = await RequestTtsAsync(text, langCode, lockedModel, lockedVoice, ct);
            }
            else if (preferred != null && preferred.Length > 0)
            {
                Exception lastError = null;
                foreach (var option in preferred)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        response = await RequestTtsAsync(text, langCode, option.Model, option.Voice, ct);
                        break;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (HypaProxyException e) when (e.Code == ProxyApi.ErrorUnauthenticated || e.Code == ProxyApi.ErrorAppCheck || e.Code == ProxyApi.ErrorQuota)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        lastError = e;
                    }
                }
                if (response == null)
                {
                    try { response = await RequestTtsAsync(text, langCode, null, null, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch { if (lastError != null) throw lastError; throw; }
                }
            }
            else
            {
                response = await RequestTtsAsync(text, langCode, null, null, ct);
            }

            if (response == null)
                throw new InvalidOperationException("TTS returned an empty response.");

            var bytes = await ResolveAudioBytesAsync(response, ct);
            var mime = string.IsNullOrEmpty(response.mime) ? "audio/mpeg" : response.mime;
            var routeModel = NormalizeModel(response.route?.provider, response.route?.model);
            var routeVoice = response.route?.voice ?? "";
            if (string.IsNullOrEmpty(routeModel)) routeModel = lockedModel ?? "";
            if (string.IsNullOrEmpty(routeVoice)) routeVoice = lockedVoice ?? "";

            return (bytes, mime, routeModel, routeVoice);
        }

        Task<TtsResponse> RequestTtsAsync(string text, string langCode, string model, string voice, CancellationToken ct)
        {
            var req = new TtsRequest
            {
                text = text,
                language = langCode,
                model = string.IsNullOrEmpty(model) ? null : model,
                voice = string.IsNullOrEmpty(voice) ? null : voice,
                inline = PreferInline ? (bool?)true : null,
            };
            return _tts.TtsAsync(req, ct);
        }

        async Task<byte[]> ResolveAudioBytesAsync(TtsResponse response, CancellationToken ct)
        {
            if (!string.IsNullOrEmpty(response.audioBase64))
                return Convert.FromBase64String(response.audioBase64);

            if (!string.IsNullOrEmpty(response.audioUrl))
                return await _tts.DownloadAudioAsync(response.audioUrl, ct);

            throw new InvalidOperationException("TTS response contained neither audioBase64 nor audioUrl.");
        }

        void RemoveInFlight(string key, CancellationTokenSource cts)
        {
            lock (_gate)
            {
                if (_inFlight.TryGetValue(key, out var current) && current.Cts == cts)
                    _inFlight.Remove(key);
            }
            cts.Dispose();
        }

        void SetState(string storyId, string langCode, OfflineDownloadState state)
        {
            lock (_gate)
            {
                _states[Key(storyId, langCode)] = state;
            }
            StateChanged?.Invoke(storyId, langCode, state);
        }

        static List<LineItem> CollectLines(StoryInfo story, string langCode)
        {
            var list = new List<LineItem>();
            var captions = story.Timeline?.Captions;
            if (captions == null) return list;
            for (var i = 0; i < captions.Length; i++)
            {
                var c = captions[i];
                if (c == null) continue;
                var text = c.TextFor(langCode);
                if (string.IsNullOrWhiteSpace(text)) continue;
                var lineId = string.IsNullOrEmpty(c.Id) ? "line-" + i : c.Id;
                list.Add(new LineItem { LineId = lineId, Text = text, TextHash = HashText(text) });
            }
            return list;
        }

        static bool MatchesAny(VoiceOption[] options, string model, string voice)
        {
            foreach (var o in options)
            {
                if (VoiceEquals(o.Model, o.Voice, model, voice))
                    return true;
            }
            return false;
        }

        static bool VoiceEquals(string modelA, string voiceA, string modelB, string voiceB)
            => string.Equals(modelA ?? "", modelB ?? "", StringComparison.Ordinal)
               && string.Equals(voiceA ?? "", voiceB ?? "", StringComparison.Ordinal);

        /// <summary>Normalizes a route's provider + model into <c>provider/model</c>, matching <see cref="VoiceLock"/>.</summary>
        public static string NormalizeModel(string provider, string model)
        {
            if (string.IsNullOrEmpty(model)) return "";
            if (model.Contains("/") || string.IsNullOrEmpty(provider)) return model;
            return provider + "/" + model;
        }

        /// <summary>Deterministic lowercase SHA-256 hex digest of a line's UTF-8 text.</summary>
        public static string HashText(string text)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                var sb = new StringBuilder(hash.Length * 2);
                for (var i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
