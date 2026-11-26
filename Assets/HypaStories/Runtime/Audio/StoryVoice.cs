using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HypaCore;
using HypaCore.Hybrid;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// Persistent audio cache for story lines (wired to the offline audio store). Keeps raw audio bytes keyed by
    /// story, language, line id, text, model, and voice so previously played or downloaded lines play offline.
    /// </summary>
    public interface IVoicePersistentCache
    {
        Task<(byte[] bytes, string mime)?> TryLoadAsync(string storyId, string langCode, string lineId, string text, string model, string voice, CancellationToken ct);
        Task SaveAsync(string storyId, string langCode, string lineId, string text, string model, string voice, byte[] bytes, string mime, CancellationToken ct);
    }

    /// <summary>
    /// The storyteller's voice, from his mouth: every line (narration, fillers, answers) through the Hypa TTS proxy (<c>/hypa/tts</c>),
    /// in the story's voice for the language (<see cref="Voices"/>). Clips are checked in <see cref="PersistentCache"/> first, cached
    /// for the session, and prefetched so the next line is usually ready before it is needed. Online fetches are saved back to
    /// <see cref="PersistentCache"/> so played lines stay available offline. If that voice fails, the line tries the story's next voice
    /// for the language, then Hypa's Auto voice. Auto's first pick in a language is kept for the rest of the story (<see cref="VoiceLock"/>),
    /// so the voice never changes mid-story. Offline cache misses immediately play silently so subtitles never stall. <see cref="Level"/>
    /// drives the lip sync.
    /// </summary>
    public sealed class StoryVoice : MonoBehaviour, IStorySpeech
    {
        AudioSource _speech;
        readonly Dictionary<string, Task<AudioClip>> _cache = new Dictionary<string, Task<AudioClip>>();
        /// <summary>When each cached fetch started (only while the debug panel is on).</summary>
        readonly Dictionary<string, double> _started = new Dictionary<string, double>();
        readonly VoiceLock _lock = new VoiceLock();
        readonly CancellationTokenSource _life = new CancellationTokenSource();
        readonly float[] _buf = new float[256];
        HypaProxyClient _proxy;
        /// <summary>Failures already logged (voice / language / error), so each shows once instead of once per line.</summary>
        readonly HashSet<string> _logged = new HashSet<string>();
        /// <summary>Voice locks already logged this story, so each shows once.</summary>
        readonly HashSet<string> _locked = new HashSet<string>();
        bool _fake, _skip;
        int _playToken;
        /// <summary>The wait before a failed line is asked for again.</summary>
        const int RetryMs = 1500;

        /// <summary>Loudness of whatever the storyteller is saying, 0..1.</summary>
        public float Level { get; private set; }
        public bool IsSpeaking => _fake || (_speech != null && _speech.isPlaying);
        public bool TtsAvailable => TtsHandler != null || _proxy != null || HypaConfig.Current.HasProxy;
        /// <summary>The story's voices for a language code, best first (see <see cref="StoryInfo.VoicesFor"/>). Null or empty = Auto.</summary>
        public Func<string, VoiceOption[]> Voices { get; set; }
        /// <summary>Current story id, used to scope persistent cache lookups and saves.</summary>
        public string StoryId { get; set; }
        /// <summary>Optional persistent cache checked before calling <c>/hypa/tts</c> and populated on every online fetch.</summary>
        public IVoicePersistentCache PersistentCache { get; set; }
        /// <summary>Optional offline predicate (for tests); defaults to <see cref="Application.internetReachability"/>.</summary>
        public Func<bool> IsOffline { get; set; }
        /// <summary>Optional proxy client override (defaults to <see cref="HypaProxyClient.FromConfig"/>).</summary>
        public HypaProxyClient ProxyClient { get => _proxy; set => _proxy = value; }
        /// <summary>Optional TTS request handler override for tests.</summary>
        public Func<TtsRequest, CancellationToken, Task<TtsResponse>> TtsHandler { get; set; }
        /// <summary>Optional signed-URL downloader override for tests; defaults to <see cref="HypaHttp.GetBytesAsync"/>.</summary>
        public Func<string, CancellationToken, Task<byte[]>> DownloadAudioBytes { get; set; }

        bool OfflineNow => IsOffline != null ? IsOffline() : Application.internetReachability == NetworkReachability.NotReachable;

        public void Init(Transform mouth)
        {
            var go = new GameObject("Voice");
            go.transform.SetParent(mouth, false);
            var s = go.AddComponent<AudioSource>();
            s.playOnAwake = false;
            s.spatialBlend = 0.6f; // from the storyteller, but always clear
            s.dopplerLevel = 0f;
            s.rolloffMode = AudioRolloffMode.Linear;
            s.minDistance = 2f; s.maxDistance = 30f;
            _speech = s;
        }

        /// <summary>Move only the audio object; keep the current clip, playback position and voice settings.</summary>
        public void SetOrigin(Transform mouth)
        {
            if (_speech == null || mouth == null || _speech.transform.parent == mouth) return;
            _speech.transform.SetParent(mouth, false);
            _speech.transform.localPosition = Vector3.zero;
        }

        void Update()
        {
            var flutter = _fake ? 0.3f + 0.5f * Mathf.Abs(Mathf.Sin(Time.time * 9.3f) * Mathf.Sin(Time.time * 5.1f + 1f)) : 0f;
            Level = Mathf.Max(Mathf.Min(1f, Rms(_speech) * 5f), flutter);
        }

        float Rms(AudioSource s)
        {
            if (s == null || !s.isPlaying) return 0f;
            s.GetOutputData(_buf, 0);
            var sum = 0f;
            for (var i = 0; i < _buf.Length; i++) sum += _buf[i] * _buf[i];
            return Mathf.Sqrt(sum / _buf.Length);
        }

        // ---------- TTS lines ----------

        /// <summary>A story was opened: Auto picks the voice again, and lines cached in the last pick's voice are dropped.</summary>
        public void NewSession()
        {
            _lock.Reset();
            _cache.Clear();
            _started.Clear();
            _locked.Clear();
        }

        /// <summary>Locks the voice for a language in this session (e.g. from a known preference or test setup).</summary>
        public void LockVoice(string langCode, VoiceOption voice) => _lock.Lock(langCode, voice);

        /// <summary>The voice currently locked for <paramref name="langCode"/>, or null.</summary>
        public VoiceOption LockedVoiceFor(string langCode) => _lock.PickFor(langCode);

        /// <summary>Warm the cache for a line that will be needed soon (next narration line, filler lines).</summary>
        public void Prefetch(string text, StoryLanguage language, string lineId = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (!TtsAvailable && PersistentCache == null) return;
            if (OfflineNow && PersistentCache == null) return;
            _ = Fetch(text, language, lineId);
        }

        string KeyFor(string text, StoryLanguage language, string lineId, out VoiceOption[] voices)
        {
            voices = Voices?.Invoke(language.Code) ?? new VoiceOption[0];
            var locked = _lock.PickFor(language.Code);
            var effective = voices.FirstOrDefault() ?? locked;
            return (StoryId ?? "") + "|" + (lineId ?? "") + "|" + effective + "|" + language.HypaLabel + "|" + text;
        }

        Task<AudioClip> Fetch(string text, StoryLanguage language, string lineId)
        {
            var key = KeyFor(text, language, lineId, out var voices);
            // a fetch that failed, or came back with no sound, is asked again
            if (_cache.TryGetValue(key, out var t) && !t.IsFaulted && !t.IsCanceled && !(t.IsCompleted && t.Result == null)) return t;
            if (HypaTrace.Enabled) _started[key] = HypaTrace.Now;
            return _cache[key] = FetchAsync(text, language, voices, lineId);
        }

        /// <summary>For the debug panel: where a line's audio is (not asked / fetching for how long / ready / failed).</summary>
        public string CacheState(string text, StoryLanguage language, string lineId = null)
        {
            if (!TtsAvailable && PersistentCache == null) return "no key: silent";
            var key = KeyFor(text, language, lineId, out _);
            if (!_cache.TryGetValue(key, out var t)) return "not asked";
            var age = _started.TryGetValue(key, out var at) ? $" {HypaTrace.Now - at:0.0}s" : "";
            if (t.IsFaulted) return "failed: " + HypaTrace.Clip(t.Exception?.GetBaseException().Message, 60);
            if (t.IsCanceled) return "cancelled";
            if (!t.IsCompleted) return "fetching" + age;
            return t.Result == null ? "no audio" : $"ready ({t.Result.length:0.0}s clip)";
        }

        /// <summary>For the debug panel: the story's voices for a language, and what Auto locked.</summary>
        public string VoiceState(StoryLanguage language)
        {
            var voices = Voices?.Invoke(language.Code) ?? new VoiceOption[0];
            var named = voices.Length > 0 ? "story voices " + string.Join(", ", voices.Select(v => v.ToString())) + "; " : "";
            return named + "auto " + _lock.Describe(language.Code);
        }

        /// <summary>For the debug panel: what the storyteller is saying right now.</summary>
        public string Speaking => _fake ? "silent line (no audio)"
            : _speech != null && _speech.isPlaying && _speech.clip != null ? $"clip {_speech.time:0.0} / {_speech.clip.length:0.0}s" : "quiet";

        HypaProxyClient GetProxyClient()
        {
            if (_proxy != null) return _proxy;
            if (!HypaConfig.Current.HasProxy)
                throw new HypaException(HypaErrorKind.MissingConfiguration, "The Hypa proxy is not configured.");
            return _proxy = HypaProxyClient.FromConfig();
        }

        async Task<HypaSpeech> CallProxyTtsAsync(string text, string label, string voice, string model, CancellationToken ct)
        {
            var req = new TtsRequest
            {
                text = text,
                language = label,
                voice = string.IsNullOrEmpty(voice) ? null : voice,
                model = string.IsNullOrEmpty(model) ? null : model,
#if UNITY_WEBGL && !UNITY_EDITOR
                inline = true,
#endif
            };

            TtsResponse res;
            try
            {
                if (TtsHandler != null)
                    res = await TtsHandler(req, ct);
                else
                    res = await GetProxyClient().TtsAsync(req, ct);
            }
            catch (HypaProxyException e)
            {
                throw e.ToHypaException();
            }

            if (res == null)
                throw new HypaException(HypaErrorKind.InvalidResponse, "TTS proxy returned an empty response.");

            byte[] bytes = null;
            if (!string.IsNullOrEmpty(res.audioBase64))
            {
                try { bytes = Convert.FromBase64String(res.audioBase64); }
                catch (FormatException e) { throw new HypaException(HypaErrorKind.InvalidResponse, "TTS proxy returned invalid base64 audio.", 0, null, e); }
            }
            else if (!string.IsNullOrEmpty(res.audioUrl))
            {
                var downloader = DownloadAudioBytes ?? HypaHttp.GetBytesAsync;
                bytes = await downloader(res.audioUrl, ct);
            }

            if (bytes == null || bytes.Length == 0)
                throw new HypaException(HypaErrorKind.InvalidResponse, "TTS proxy returned no audio.");

            return new HypaSpeech
            {
                AudioUrl = res.audioUrl,
                AudioBase64 = res.audioBase64,
                AudioBytes = bytes,
                Mime = res.mime,
                SampleRate = res.sampleRate,
                Provider = res.route?.provider,
                Model = res.route?.model,
                Voice = res.route?.voice,
            };
        }

        async Task<(byte[] bytes, string mime, VoiceOption matchedVoice)?> TryLoadFromPersistentCacheAsync(
            string text, StoryLanguage language, VoiceOption[] voices, string lineId)
        {
            if (PersistentCache == null) return null;

            var candidates = new List<VoiceOption>();
            if (voices.Length > 0)
            {
                foreach (var v in voices) candidates.Add(v);
            }
            else
            {
                candidates.Add(_lock.PickFor(language.Code)); // null before first lock, or the locked voice
            }

            foreach (var candidate in candidates)
            {
                try
                {
                    var hit = await PersistentCache.TryLoadAsync(
                        StoryId, language.Code, lineId, text, candidate?.Model, candidate?.Voice, _life.Token);
                    if (hit.HasValue && hit.Value.bytes != null && hit.Value.bytes.Length > 0)
                        return (hit.Value.bytes, hit.Value.mime, candidate);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    Warn($"persistent audio cache read failed for {language.HypaLabel}: {e.Message}");
                    return null;
                }
            }
            return null;
        }

        async Task<AudioClip> FetchAsync(string text, StoryLanguage language, VoiceOption[] voices, string lineId)
        {
            var cached = await TryLoadFromPersistentCacheAsync(text, language, voices, lineId);
            if (cached.HasValue)
            {
                if (cached.Value.matchedVoice != null)
                {
                    _lock.Lock(language.Code, cached.Value.matchedVoice);
                    if (_locked.Add(language.Code + "|" + cached.Value.matchedVoice))
                        Debug.Log($"Hypa Stories: {language.HypaLabel} voice locked to {cached.Value.matchedVoice} from cache.");
                }
                return await HypaAudioPlayer.LoadClipFromBytesAsync(cached.Value.bytes, cached.Value.mime, _life.Token);
            }

            // Cache miss while offline (or without a proxy): skip network and let PrepareAsync fall back to silent immediately.
            if (OfflineNow || !TtsAvailable) return null;

            var label = language.HypaLabel;
            HypaSpeech speech = null;
            VoiceOption requested = null;
            foreach (var voice in voices)
            {
                try
                {
                    requested = voice;
                    speech = await CallProxyTtsAsync(text, label, voice.Voice, voice.Model, _life.Token);
                    _lock.Lock(language.Code, VoiceLock.Pick(speech) ?? voice);
                    break;
                }
                catch (HypaException e) when (e.Kind != HypaErrorKind.MissingConfiguration && e.Kind != HypaErrorKind.Unauthorized)
                {
                    if (OfflineNow || e.Kind == HypaErrorKind.Offline) return null;
                    Warn($"voice {voice} failed for {label} ({e.Message}); trying the next voice.");
                }
            }
            if (speech == null)
            {
                // Auto (pick = null) for the first line in the language, then the voice it picked.
                speech = await _lock.SpeakAsync(language.Code, pick =>
                {
                    requested = pick;
                    return CallProxyTtsAsync(text, label, pick?.Voice, pick?.Model, _life.Token);
                });
                var locked = _lock.PickFor(language.Code);
                if (locked != null && _locked.Add(language.Code + "|" + locked)) Debug.Log($"Hypa Stories: {label} voice locked to {locked} for this story.");
            }

            if (PersistentCache != null && speech?.AudioBytes != null && speech.AudioBytes.Length > 0)
            {
                var savedModel = !string.IsNullOrEmpty(speech.Provider) && !string.IsNullOrEmpty(speech.Model) && !speech.Model.Contains("/")
                    ? speech.Provider + "/" + speech.Model
                    : (!string.IsNullOrEmpty(speech.Model) ? speech.Model : requested?.Model);
                var savedVoice = !string.IsNullOrEmpty(speech.Voice) ? speech.Voice : requested?.Voice;
                try
                {
                    await PersistentCache.SaveAsync(
                        StoryId, language.Code, lineId, text, savedModel, savedVoice, speech.AudioBytes, speech.Mime, _life.Token);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    Warn($"persistent audio cache save failed for {label}: {e.Message}");
                }
            }

            return await HypaAudioPlayer.LoadClipFromBytesAsync(speech.AudioBytes, speech.Mime, _life.Token); // main thread: we were called from it
        }

        Task<HypaSpeech> Speak(string text, string language, string voice, string model)
        {
            HypaProxyClient proxy;
            try { proxy = HypaProxyClient.FromConfig(); }
            catch (ArgumentException e) { throw new HypaException(HypaErrorKind.MissingConfiguration, e.Message); }
            return proxy.SpeechAsync(text, language, voice, model, _life.Token);
        }

        /// <summary>A line with no audio, "spoken" for about as long as it would take to say.</summary>
        public static SpeechLine Silent(string text) => new SpeechLine { Text = text, Seconds = 0.25f + text.Length * 0.028f };

        public Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct)
            => PrepareAsync(text, language, ct, null);

        public async Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct, string lineId)
        {
            if (!TtsAvailable && PersistentCache == null) return Silent(text);
            try
            {
                var clip = await WithCancellation(Fetch(text, language, lineId), ct);
                return clip != null ? new SpeechLine { Text = text, Clip = clip, Seconds = clip.length } : Silent(text);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception first)
            {
                if (OfflineNow || (first is HypaException he && he.Kind == HypaErrorKind.Offline))
                {
                    if (HypaTrace.Enabled) HypaTrace.Add("voice", $"{language.Code} offline cache miss: plays silently");
                    return Silent(text);
                }

                if (HypaTrace.Enabled) HypaTrace.Add("voice", $"{language.Code} line failed ({first.GetBaseException().Message}); retrying in {RetryMs / 1000f:0.0}s");
                // once more (a failed fetch isn't kept in the cache, so this asks again) before the line plays silently; after a
                // pause, since an instant retry of a busy or rate-limited service fails the same way
                try
                {
                    await HypaAsync.Delay(RetryMs, ct);
                    if (OfflineNow) return Silent(text);
                    var clip = await WithCancellation(Fetch(text, language, lineId), ct);
                    if (clip != null) return new SpeechLine { Text = text, Clip = clip, Seconds = clip.length };
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e) { first = e; }
                Warn($"no voice could speak this {language.HypaLabel} line, it plays silently: {first.Message}");
                if (HypaTrace.Enabled) HypaTrace.Add("voice", $"{language.Code} line SILENT after retry: {first.GetBaseException().Message}");
                return Silent(text);
            }
        }

        void Warn(string message)
        {
            if (_logged.Add(message)) Debug.LogWarning("Hypa Stories: " + message);
        }

        static async Task<T> WithCancellation<T>(Task<T> task, CancellationToken ct)
        {
            if (!ct.CanBeCanceled || task.IsCompleted) return await task;
            var cancelled = new TaskCompletionSource<bool>();
            using (ct.Register(() => cancelled.TrySetResult(true)))
                if (await Task.WhenAny(task, cancelled.Task) != task) throw new OperationCanceledException(ct);
            return await task;
        }

        public async Task PlayAsync(SpeechLine line, Action<double> onStart, CancellationToken ct)
        {
            var token = ++_playToken;
            _skip = false;
            if (line.Clip != null) { _speech.clip = line.Clip; _speech.volume = 1f; _speech.Play(); }
            else _fake = true;
            onStart?.Invoke(Time.realtimeSinceStartupAsDouble * 1000.0);
            var end = Time.realtimeSinceStartup + (line.Clip != null ? line.Clip.length + 0.5f : line.Seconds);
            try
            {
                while (token == _playToken && !_skip && Time.realtimeSinceStartup < end && (line.Clip == null || _speech.isPlaying))
                {
                    await HypaAsync.NextFrame(ct);
                }
            }
            finally
            {
                if (token == _playToken)
                {
                    _fake = false;
                    if (_speech.isPlaying) _speech.Stop();
                }
            }
        }

        public void SkipCurrent() => _skip = true;

        public void StopAll()
        {
            _playToken++;
            _fake = false;
            if (_speech != null) _speech.Stop();
        }

        void OnDestroy()
        {
            _life.Cancel();
            _life.Dispose();
        }
    }

    /// <summary>
    /// Keeps the storyteller on one voice for a story. Hypa's Auto routes every request on its own (and fails over to another model,
    /// with another voice, when one fails), so line by line the voice could change mid-story. The first Auto line in a language picks;
    /// every later line in that language asks for that provider/model and voice. <see cref="Reset"/> (a story opened) lets Auto pick
    /// again. A locked voice the service then refuses (it spoke, but will not take that voice by name) is dropped, and this line
    /// and the rest of that language go back to Auto, so the line is never left silent. Pure, unit tested.
    /// </summary>
    public sealed class VoiceLock
    {
        Dictionary<string, Task<VoiceOption>> _picks = new Dictionary<string, Task<VoiceOption>>();

        /// <summary>The voice locked for a language code, or null before Auto has picked.</summary>
        public VoiceOption PickFor(string lang)
            => _picks.TryGetValue(lang, out var t) && t.Status == TaskStatus.RanToCompletion ? t.Result : null;

        /// <summary>Locks <paramref name="lang"/> to <paramref name="voice"/> for the current session.</summary>
        public void Lock(string lang, VoiceOption voice)
        {
            if (string.IsNullOrEmpty(lang) || voice == null || string.IsNullOrEmpty(voice.Model) || string.IsNullOrEmpty(voice.Voice)) return;
            _picks[lang] = Task.FromResult(voice);
        }

        public void Reset() => _picks = new Dictionary<string, Task<VoiceOption>>();

        /// <summary>For the debug panel: not picked yet / picking / the locked voice / back on Auto.</summary>
        public string Describe(string lang)
        {
            if (!_picks.TryGetValue(lang, out var t)) return "not picked yet";
            if (!t.IsCompleted) return "picking (first line in flight)";
            if (t.Status != TaskStatus.RanToCompletion) return "pick failed, will pick again";
            return t.Result == null ? "unlocked (each line asks Auto)" : "locked to " + t.Result;
        }

        /// <summary>
        /// Speaks a line in the language's locked voice. <paramref name="speak"/>(null) is Auto. The first call for a language makes the
        /// pick; calls that come while it runs wait for it instead of asking Auto too. If the first call fails, the next one picks.
        /// A reply that doesn't name its provider, model and voice can't be locked, so that language stays on Auto.
        /// </summary>
        public Task<HypaSpeech> SpeakAsync(string lang, Func<VoiceOption, Task<HypaSpeech>> speak) => SpeakAsync(_picks, lang, speak);

        static async Task<HypaSpeech> SpeakAsync(Dictionary<string, Task<VoiceOption>> picks, string lang, Func<VoiceOption, Task<HypaSpeech>> speak)
        {
            if (picks.TryGetValue(lang, out var pending))
            {
                VoiceOption pick;
                try { pick = await pending; }
                catch (OperationCanceledException) { return await SpeakAsync(picks, lang, speak); } // the first call failed: pick again
                if (pick == null) return await speak(null);
                try { return await speak(pick); }
                catch (HypaException e) when (Refused(e))
                {
                    // the voice Auto used can't be asked for by name in this language (seen 2026-11-17: Auto speaks Spanish with
                    // google/gemini-2.5-pro-tts, then refuses it by name, "cannot speak Spanish"). Never fall silent for it: this
                    // line and the rest of the story in this language go to Auto.
                    picks[lang] = Task.FromResult<VoiceOption>(null);
                    return await speak(null);
                }
                catch (HypaException e) when (Transient(e))
                {
                    try { return await speak(pick); }                                  // a blip: the same voice once more
                    catch (HypaException e2) when (Refused(e2))
                    {
                        picks[lang] = Task.FromResult<VoiceOption>(null);
                        return await speak(null);
                    }
                    catch (HypaException e2) when (Transient(e2)) { return await speak(null); } // then Auto, this line only
                }
            }
            var made = new TaskCompletionSource<VoiceOption>();
            picks[lang] = made.Task;
            try
            {
                var speech = await speak(null);
                made.SetResult(Pick(speech));
                return speech;
            }
            catch
            {
                picks.Remove(lang);
                made.SetCanceled();
                throw;
            }
        }

        /// <summary>The service turned the request down (that model or voice can't be used for this language).</summary>
        static bool Refused(HypaException e) => e.Kind == HypaErrorKind.BadRequest || e.Kind == HypaErrorKind.ToolError;

        /// <summary>A passing failure worth one more try.</summary>
        static bool Transient(HypaException e) => e.Kind == HypaErrorKind.Timeout || e.Kind == HypaErrorKind.Offline
            || e.Kind == HypaErrorKind.Unavailable || e.Kind == HypaErrorKind.Server || e.Kind == HypaErrorKind.RateLimited
            || e.Kind == HypaErrorKind.InvalidResponse;

        /// <summary>The voice Auto used, as a model and voice to ask for again. Null when the reply doesn't name them.</summary>
        public static VoiceOption Pick(HypaSpeech speech)
            => speech == null || string.IsNullOrEmpty(speech.Provider) || string.IsNullOrEmpty(speech.Model) || string.IsNullOrEmpty(speech.Voice)
                ? null
                : new VoiceOption { Model = speech.Model.Contains("/") ? speech.Model : speech.Provider + "/" + speech.Model, Voice = speech.Voice };
    }
}
