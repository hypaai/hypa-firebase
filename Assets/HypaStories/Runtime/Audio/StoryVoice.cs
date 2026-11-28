using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HypaCore;
using HypaCore.Hybrid;
using HypaCore.Offline;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// The storyteller's voice, from his mouth: every line (narration, fillers, answers) through the 5-tier TTS chain:
    /// Tiers 1–3 via the Hypa proxy (<c>/hypa/tts</c>: Gemini Flash Lite TTS → Gemini Flash TTS → Hypa TTS),
    /// Tier 4 via strict same-language on-device OS TTS (<see cref="IDeviceTts"/>),
    /// and Tier 5 via silent timed captions (<see cref="Silent"/>).
    /// Clips are cached for the session and can be prefetched. <see cref="Level"/> drives the lip sync.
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
        /// <summary>Failures already logged (voice / language / error), so each shows once instead of once per line.</summary>
        readonly HashSet<string> _logged = new HashSet<string>();
        /// <summary>Voice locks already logged this story, so each shows once.</summary>
        readonly HashSet<string> _locked = new HashSet<string>();
        bool _fake, _deviceSpeaking, _skip;
        string _deviceLocale;
        CancellationTokenSource _devicePlayCts;
        int _playToken;
        /// <summary>The wait before a failed line is asked for again.</summary>
        const int RetryMs = 1500;

        /// <summary>Optional test override for Tier 4 on-device TTS. When null, uses <see cref="DeviceTts.Current"/>.</summary>
        public IDeviceTts DeviceTtsOverride { get; set; }

        /// <summary>Test hooks for deterministic EditMode verification without live network.</summary>
        public Func<bool> IsOnlineOverride { get; set; }
        public Func<bool> TtsAvailableOverride { get; set; }
        public Func<string, StoryLanguage, CancellationToken, Task<AudioClip>> FetchOverride { get; set; }
        public Func<TimeSpan, CancellationToken, Task> SilentDelayOverride { get; set; }
        public int RetryDelayMs { get; set; } = RetryMs;

        IDeviceTts ActiveDeviceTts => DeviceTtsOverride ?? DeviceTts.Current;
        bool IsOnline => IsOnlineOverride != null ? IsOnlineOverride() : NetworkMonitor.Current.IsOnline;

        /// <summary>Loudness of whatever the storyteller is saying, 0..1.</summary>
        public float Level { get; private set; }
        public bool IsSpeaking => _fake || _deviceSpeaking || (_speech != null && _speech.isPlaying);
        public bool TtsAvailable => TtsAvailableOverride != null ? TtsAvailableOverride() : HypaConfig.Current.HasProxy;
        /// <summary>The story's voices for a language code, best first (see <see cref="StoryInfo.VoicesFor"/>). Null or empty = Auto.</summary>
        public Func<string, VoiceOption[]> Voices { get; set; }
        /// <summary>Voices Hypa refused by name for a language ("yo|model voice"): not asked again this run.</summary>
        readonly HashSet<string> _refused = new HashSet<string>();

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
            var flutter = (_fake || _deviceSpeaking)
                ? 0.3f + 0.5f * Mathf.Abs(Mathf.Sin(Time.time * 9.3f) * Mathf.Sin(Time.time * 5.1f + 1f))
                : 0f;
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

        /// <summary>Warm the cache for a line that will be needed soon (next narration line, filler lines).</summary>
        public void Prefetch(string text, StoryLanguage language)
        {
            if (TtsAvailable && IsOnline && !string.IsNullOrWhiteSpace(text)) _ = Fetch(text, language);
        }

        string KeyFor(string text, StoryLanguage language, out VoiceOption[] voices)
        {
            voices = Voices?.Invoke(language.Code) ?? new VoiceOption[0];
            return voices.FirstOrDefault() + "|" + language.HypaLabel + "|" + text;
        }

        Task<AudioClip> Fetch(string text, StoryLanguage language)
        {
            var key = KeyFor(text, language, out var voices);
            // a fetch that failed, or came back with no sound, is asked again
            if (_cache.TryGetValue(key, out var t) && !t.IsFaulted && !t.IsCanceled && !(t.IsCompleted && t.Result == null)) return t;
            if (HypaTrace.Enabled) _started[key] = HypaTrace.Now;
            return _cache[key] = FetchAsync(text, language, voices);
        }

        /// <summary>For the debug panel: where a line's audio is (not asked / fetching for how long / ready / failed).</summary>
        public string CacheState(string text, StoryLanguage language)
        {
            if (!TtsAvailable) return "no key: silent";
            var key = KeyFor(text, language, out _);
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
        public string Speaking => _deviceSpeaking ? $"device voice ({_deviceLocale})"
            : _fake ? "silent line (no audio)"
            : _speech != null && _speech.isPlaying && _speech.clip != null ? $"clip {_speech.time:0.0} / {_speech.clip.length:0.0}s" : "quiet";

        async Task<AudioClip> FetchAsync(string text, StoryLanguage language, VoiceOption[] voices)
        {
            var label = language.HypaLabel;
            HypaSpeech speech = null;
            foreach (var voice in voices)
            {
                var id = language.Code + "|" + voice;
                if (_refused.Contains(id)) continue;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    speech = await Speak(text, label, voice.Voice, voice.Model);
                    // every line: which named voice spoke and how long it took (to drop the voices that never speak, or are slow)
                    Debug.Log($"Hypa Stories: tts {label} named {voice} → {speech.Provider}/{speech.Model} {speech.Voice}: {watch.ElapsedMilliseconds} ms, {text.Length} chars");
                    break;
                }
                catch (HypaException e) when (e.Kind != HypaErrorKind.MissingConfiguration && e.Kind != HypaErrorKind.Unauthorized)
                {
                    if (VoiceLock.Refused(e)) _refused.Add(id);
                    Debug.LogWarning($"Hypa Stories: tts {label} named {voice} FAILED after {watch.ElapsedMilliseconds} ms ({e.Message}); trying the next voice.");
                }
            }
            if (speech == null)
            {
                // Auto (pick = null) for the first line in the language, then the voice it picked.
                var watch = System.Diagnostics.Stopwatch.StartNew();
                speech = await _lock.SpeakAsync(language.Code, pick => Speak(text, label, pick?.Voice, pick?.Model));
                Debug.Log($"Hypa Stories: tts {label} auto → {speech.Provider}/{speech.Model} {speech.Voice}: {watch.ElapsedMilliseconds} ms, {text.Length} chars");
                var locked = _lock.PickFor(language.Code);
                if (locked != null && _locked.Add(language.Code + "|" + locked)) Debug.Log($"Hypa Stories: {label} voice locked to {locked} for this story.");
            }
            return await HypaAudioPlayer.LoadClipAsync(speech, _life.Token); // main thread: we were called from it
        }

        Task<HypaSpeech> Speak(string text, string language, string voice, string model)
        {
            HypaProxyClient proxy;
            try { proxy = HypaProxyClient.FromConfig(); }
            catch (ArgumentException e) { throw new HypaException(HypaErrorKind.MissingConfiguration, e.Message); }
            return proxy.SpeechAsync(text, language, voice, model, _life.Token);
        }

        /// <summary>A line with no audio, "spoken" for about as long as it would take to say.</summary>
        public static SpeechLine Silent(string text) => new SpeechLine { Text = text, Seconds = 0.25f + (text?.Length ?? 0) * 0.028f };

        /// <summary>Builds a Tier 4 (strict same-language on-device TTS) or Tier 5 (silent captions) fallback line.</summary>
        SpeechLine FallbackLine(string text, StoryLanguage language)
        {
            var line = Silent(text ?? "");
            var locale = DeviceTtsLocale.ForLanguageCode(language?.Code);
            var device = ActiveDeviceTts;
            if (device != null && device.Available && !string.IsNullOrEmpty(locale) && device.SupportsLanguage(locale))
                line.DeviceLocale = locale;
            return line;
        }

        Task<AudioClip> FetchLineAsync(string text, StoryLanguage language, CancellationToken ct)
            => FetchOverride != null ? FetchOverride(text, language, ct) : WithCancellation(Fetch(text, language), ct);

        public async Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (!TtsAvailable || !IsOnline) return FallbackLine(text, language);
            try
            {
                var clip = await FetchLineAsync(text, language, ct);
                return clip != null ? new SpeechLine { Text = text, Clip = clip, Seconds = clip.length } : FallbackLine(text, language);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception first)
            {
                if (HypaTrace.Enabled) HypaTrace.Add("voice", $"{language.Code} line failed ({first.GetBaseException().Message}); retrying in {RetryDelayMs / 1000f:0.0}s");
                // once more (a failed fetch isn't kept in the cache, so this asks again) before falling back to Tier 4/5; after a
                // pause, since an instant retry of a busy or rate-limited service fails the same way
                try
                {
                    if (RetryDelayMs > 0) await HypaAsync.Delay(RetryDelayMs, ct);
                    var clip = await FetchLineAsync(text, language, ct);
                    if (clip != null) return new SpeechLine { Text = text, Clip = clip, Seconds = clip.length };
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e) { first = e; }

                var fallback = FallbackLine(text, language);
                if (!string.IsNullOrEmpty(fallback.DeviceLocale))
                {
                    Warn($"cloud voice failed for {language.HypaLabel} ({first.Message}); using on-device {fallback.DeviceLocale} voice.");
                    if (HypaTrace.Enabled) HypaTrace.Add("voice", $"{language.Code} line DEVICE TTS ({fallback.DeviceLocale}) after retry");
                }
                else
                {
                    Warn($"no voice could speak this {language.HypaLabel} line, it plays silently: {first.Message}");
                    if (HypaTrace.Enabled) HypaTrace.Add("voice", $"{language.Code} line SILENT after retry: {first.GetBaseException().Message}");
                }
                return fallback;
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
            if (line == null) return;
            ct.ThrowIfCancellationRequested();

            var token = ++_playToken;
            _skip = false;
            var onStartFired = false;

            // Tier 1-3: cloud AudioClip playback.
            if (line.Clip != null && _speech != null)
            {
                _speech.clip = line.Clip;
                _speech.volume = 1f;
                _speech.Play();
                onStart?.Invoke(Time.realtimeSinceStartupAsDouble * 1000.0);
                var clipEnd = Time.realtimeSinceStartup + line.Clip.length + 0.5f;
                try
                {
                    while (token == _playToken && !_skip && Time.realtimeSinceStartup < clipEnd && _speech.isPlaying)
                        await HypaAsync.NextFrame(ct);
                }
                finally
                {
                    if (token == _playToken && _speech != null && _speech.isPlaying) _speech.Stop();
                }
                return;
            }

            // Tier 4: strict same-language on-device OS TTS.
            if (!string.IsNullOrEmpty(line.DeviceLocale))
            {
                var device = ActiveDeviceTts;
                if (device != null && device.Available && device.SupportsLanguage(line.DeviceLocale))
                {
                    var playCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _life.Token);
                    _devicePlayCts = playCts;
                    _deviceSpeaking = true;
                    _deviceLocale = line.DeviceLocale;
                    var fellThroughToSilent = false;
                    try
                    {
                        onStartFired = true;
                        onStart?.Invoke(Time.realtimeSinceStartupAsDouble * 1000.0);
                        await device.SpeakAsync(line.Text ?? "", line.DeviceLocale, playCts.Token);
                        return;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_life.IsCancellationRequested)
                    {
                        // Stopped via SkipCurrent() or StopAll().
                        return;
                    }
                    catch (Exception e) when (!(e is OperationCanceledException))
                    {
                        Warn($"on-device {line.DeviceLocale} voice failed ({e.Message}); continuing silently.");
                        fellThroughToSilent = true;
                    }
                    finally
                    {
                        if (token == _playToken)
                        {
                            _deviceSpeaking = false;
                            _deviceLocale = null;
                            if (ReferenceEquals(_devicePlayCts, playCts)) _devicePlayCts = null;
                        }
                        playCts.Dispose();
                    }
                    if (!fellThroughToSilent || token != _playToken || _skip) return;
                }
            }

            // Tier 5: silent caption timing.
            _fake = true;
            if (!onStartFired) onStart?.Invoke(Time.realtimeSinceStartupAsDouble * 1000.0);
            var seconds = line.Seconds > 0f ? line.Seconds : Silent(line.Text ?? "").Seconds;
            try
            {
                if (SilentDelayOverride != null)
                {
                    await SilentDelayOverride(TimeSpan.FromSeconds(seconds), ct);
                }
                else
                {
                    var end = Time.realtimeSinceStartup + seconds;
                    while (token == _playToken && !_skip && Time.realtimeSinceStartup < end)
                        await HypaAsync.NextFrame(ct);
                }
            }
            finally
            {
                if (token == _playToken) _fake = false;
            }
        }

        public void SkipCurrent()
        {
            _skip = true;
            var cts = _devicePlayCts;
            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            if (_deviceSpeaking) ActiveDeviceTts?.Stop();
        }

        public void StopAll()
        {
            _playToken++;
            _fake = false;
            _deviceSpeaking = false;
            _deviceLocale = null;
            var cts = _devicePlayCts;
            _devicePlayCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            ActiveDeviceTts?.Stop();
            if (_speech != null) _speech.Stop();
        }

        void OnDestroy()
        {
            StopAll();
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
        internal static bool Refused(HypaException e) => e.Kind == HypaErrorKind.BadRequest || e.Kind == HypaErrorKind.ToolError;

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
