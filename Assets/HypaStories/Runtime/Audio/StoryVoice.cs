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
    /// <para>In a Story Circle (<see cref="Share"/>) a line is asked of Hypa once: the device that needs it first speaks it and puts
    /// the clip in the room (<see cref="VoiceShare"/>); the other device plays that clip, so both players hear the same voice
    /// and the same take. A device speaks a line itself only when the clip has not come in time, and then in the room's voice.</para>
    /// </summary>
    public sealed class StoryVoice : MonoBehaviour, IStorySpeech, ISharedSpeech
    {
        AudioSource _speech;
        /// <summary>A line's audio: being spoken here, or <see cref="Received"/> from another device through the room.</summary>
        sealed class Cached { public Task<AudioClip> Task; public bool Received; }
        readonly Dictionary<string, Cached> _cache = new Dictionary<string, Cached>();
        /// <summary>Languages whose room voice has been looked for before this device first spoke in them.</summary>
        readonly HashSet<string> _roomVoiceLooked = new HashSet<string>();
        VoiceShare _share;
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
        /// <summary>
        /// How long a story line from the host may take to come through the room once this device needs it. The host announces a line
        /// only after it has put its clip in the room, so this is only for a clip that never made it.
        /// </summary>
        public const int ReceiveWaitMs = 8000;
        /// <summary>How long a clip of another player's answer may take: that player's device is still asking Hypa for it (the proxy waits 40 s).</summary>
        public const int RelayWaitMs = 40000;
        /// <summary>How long the host holds a line back for its clip to reach the room, so the other device has it when the line starts.</summary>
        public const int PublishWaitMs = 6000;
        /// <summary>How long to look at the room for its voice before this device speaks first in a language.</summary>
        const int RoomVoiceLookMs = 2000;

        /// <summary>Who is asking for a line: this device's own speech, the story's narration, or another player's answer.</summary>
        enum Use { Own, Narration, Relayed }

        /// <summary>
        /// The circle this voice is in, or null (alone). Set when a circle is made or joined and cleared when it ends; it drops
        /// the lines fetched so far, so none is left unshared.
        /// </summary>
        public VoiceShare Share
        {
            get => _share;
            set
            {
                if (_share == value) return;
                _share?.CancelWaits();
                _share = value;
                _cache.Clear();
                _roomVoiceLooked.Clear();
            }
        }

        /// <summary>True in a circle as a guest: the story's lines are the host's, and this device plays them as they come.</summary>
        public bool ListensToRoom => _share != null && !_share.Refused && _share.IsGuest;

        /// <summary>Optional test override for Tier 4 on-device TTS. When null, uses <see cref="DeviceTts.Current"/>.</summary>
        public IDeviceTts DeviceTtsOverride { get; set; }

        /// <summary>Test hooks for deterministic EditMode verification without live network.</summary>
        public Func<bool> IsOnlineOverride { get; set; }
        public Func<bool> TtsAvailableOverride { get; set; }
        public Func<string, StoryLanguage, CancellationToken, Task<AudioClip>> FetchOverride { get; set; }
        public Func<TimeSpan, CancellationToken, Task> SilentDelayOverride { get; set; }
        public int RetryDelayMs { get; set; } = RetryMs;

        IDeviceTts ActiveDeviceTts => DeviceTtsOverride ?? DeviceTts.Current;
        bool CanUseProxy => TtsAvailable && IsOnline;
        bool IsOnline => IsOnlineOverride != null ? IsOnlineOverride() : NetworkMonitor.Current.IsOnline;

        /// <summary>Loudness of whatever the storyteller is saying, 0..1.</summary>
        public float Level { get; private set; }
        public bool IsSpeaking => _fake || _deviceSpeaking || (_speech != null && _speech.isPlaying);
        public bool TtsAvailable => TtsAvailableOverride != null ? TtsAvailableOverride() : ForceTts ?? HypaConfig.Current.HasProxy;
        /// <summary>For tests: stands in for the configured proxy.</summary>
        public bool? ForceTts { get; set; }
        /// <summary>For tests: how a speech reply becomes a clip (default <see cref="HypaAudioPlayer.LoadClipAsync"/>).</summary>
        public Func<HypaSpeech, CancellationToken, Task<AudioClip>> ClipLoader { get; set; }
        /// <summary>For tests: the waits (default <see cref="HypaAsync.Delay"/>), so a timeout can be fired by hand.</summary>
        public Func<int, CancellationToken, Task> DelayFn { get; set; }
        Task Delay(int ms, CancellationToken ct) => (DelayFn ?? HypaAsync.Delay)(ms, ct);
        Task<AudioClip> Load(HypaSpeech speech) => (ClipLoader ?? HypaAudioPlayer.LoadClipAsync)(speech, _life.Token);
        /// <summary>For tests: speaks a line in place of a call to the Hypa proxy (text, language label, voice, model).</summary>
        public Func<string, string, string, string, CancellationToken, Task<HypaSpeech>> SpeakOverride { get; set; }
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
            _roomVoiceLooked.Clear();
            if (_share != null) { _share.CancelWaits(); _ = _share.RefreshQuietlyAsync(); }
        }

        /// <summary>
        /// Warm the cache for a line that will be needed soon (next narration line, filler lines). As a circle's guest this waits for
        /// the host's clip and never asks Hypa.
        /// </summary>
        public void Prefetch(string text, StoryLanguage language)
        {
            if ((CanUseProxy || _share != null) && !string.IsNullOrWhiteSpace(text)) _ = Start(text, language, Use.Narration);
        }

        string KeyFor(string text, StoryLanguage language, out VoiceOption[] voices)
        {
            voices = Voices?.Invoke(language.Code) ?? new VoiceOption[0];
            return voices.FirstOrDefault() + "|" + language.HypaLabel + "|" + text;
        }

        static bool Healthy(Task<AudioClip> t) => !t.IsFaulted && !t.IsCanceled && !(t.IsCompleted && t.Result == null);

        /// <summary>
        /// The line's audio, started if it is not already on its way. A failed fetch, or one that came back with no sound, is asked
        /// again. In a circle the clip comes from the room when another device makes it: always for another player's answer, as a
        /// guest for the story's lines, and for any line the room already has (a host that took over mid-story finds what the
        /// old host said). Otherwise it is spoken here, and shared.
        /// </summary>
        Cached Start(string text, StoryLanguage language, Use use)
        {
            var key = KeyFor(text, language, out var voices);
            if (_cache.TryGetValue(key, out var hit) && Healthy(hit.Task)) return hit;
            if (HypaTrace.Enabled) _started[key] = HypaTrace.Now;
            // a room that refuses clips (rules not deployed) carries no voice: speak here, as when alone
            var share = _share != null && !_share.Refused ? _share : null;
            var sk = RoomAudioKey.For(language.Code, text);
            var receive = share != null && (use == Use.Relayed || share.Has(sk) || (use == Use.Narration && share.IsGuest));
            Cached entry;
            // The wait for the room's clip, and asking Hypa here if it does not come, are one task, cached and started when the line is
            // first wanted (prefetched ahead). The guest's line is cancelled and asked again each time the host names the next one, so a
            // fallback that only began once a line was being played never got the chance to speak: the participant heard nothing.
            if (receive && CanUseProxy) entry = new Cached { Received = true, Task = ReceiveOrSpeakAsync(text, language, voices, share, sk, use) };
            else if (receive) entry = new Cached { Received = true, Task = ReceiveAsync(share, sk) };
            else if (!CanUseProxy) entry = new Cached { Task = Task.FromResult<AudioClip>(null) };
            else entry = new Cached { Task = SpeakAsync(text, language, voices, share, sk, use != Use.Own) };
            return _cache[key] = entry;
        }

        /// <summary>The clip another device put in the room, decoded. Waits as long as it takes: the caller decides when to give up.</summary>
        async Task<AudioClip> ReceiveAsync(VoiceShare share, string sk)
        {
            var audio = await share.WaitFor(sk);
            return await Load(new HypaSpeech
            {
                AudioBase64 = audio.data, Mime = audio.mime, SampleRate = audio.sampleRate, Voice = audio.voice, Model = audio.model,
            });
        }

        /// <summary>
        /// The clip another device puts in the room, or, if it has not come within <see cref="ReceiveWaitMs"/> (<see cref="RelayWaitMs"/>
        /// for another player's answer) or the room refuses clips, the line asked of Hypa here in the room's voice. The room's clip is
        /// still taken if it lands before this device's own.
        /// </summary>
        async Task<AudioClip> ReceiveOrSpeakAsync(string text, StoryLanguage language, VoiceOption[] voices, VoiceShare share, string sk, Use use)
        {
            var room = ReceiveAsync(share, sk);
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(_life.Token))
            {
                var timer = Delay(use == Use.Relayed ? RelayWaitMs : ReceiveWaitMs, stop.Token);
                var done = await Task.WhenAny(room, timer, share.RefusedTask);
                stop.Cancel();
                if (done == room && room.Status == TaskStatus.RanToCompletion && room.Result != null) return room.Result;
                // the wait was dropped (a new story, the circle left): this line is no longer wanted, so nothing is asked of Hypa
                if (done == room && room.IsCanceled) throw new OperationCanceledException();
            }
            _life.Token.ThrowIfCancellationRequested();
            if (!share.Refused) Warn($"a shared {language.HypaLabel} line did not arrive in time; speaking it here in the room's voice");
            var own = SpeakAsync(text, language, voices, share.Refused ? null : share, sk, false);
            var first = await Task.WhenAny(room, own);
            if (first == room && room.Status == TaskStatus.RanToCompletion && room.Result != null) return room.Result;
            return await own;
        }

        /// <summary>For the debug panel: where a line's audio is (not asked / fetching for how long / ready / failed).</summary>
        public string CacheState(string text, StoryLanguage language)
        {
            if (!TtsAvailable && _share == null) return "no key: silent";
            var key = KeyFor(text, language, out _);
            if (!_cache.TryGetValue(key, out var entry)) return "not asked";
            var t = entry.Task;
            var age = _started.TryGetValue(key, out var at) ? $" {HypaTrace.Now - at:0.0}s" : "";
            if (t.IsFaulted) return "failed: " + HypaTrace.Clip(t.Exception?.GetBaseException().Message, 60);
            if (t.IsCanceled) return "cancelled";
            if (!t.IsCompleted) return "fetching" + age;
            return t.Result == null ? "no audio" : $"ready ({t.Result.length:0.0}s clip{(entry.Received ? ", from the room" : "")})";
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

        /// <summary>
        /// Asks Hypa for the line (the only place this voice does), then plays it from the same bytes it shares with the room. In a
        /// circle the room's voice for the language comes first, so every clip in the circle is in one voice.
        /// </summary>
        async Task<AudioClip> SpeakAsync(string text, StoryLanguage language, VoiceOption[] voices, VoiceShare share, string sk, bool awaitShare)
        {
            var label = language.HypaLabel;
            if (share != null) voices = await RoomVoicesAsync(share, language, voices);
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
            var clip = await Load(speech); // main thread: we were called from it
            if (share != null && clip != null) await ShareAsync(share, sk, language, speech, awaitShare);
            return clip;
        }

        /// <summary>
        /// The voices to try for a line in a circle: the room's voice for the language first (what its clips were spoken in), then the
        /// story's own. Before this device has spoken in the language it looks at the room once, so a guest that has to speak, or a
        /// host that took over, joins the voice already in use instead of letting Auto pick another.
        /// </summary>
        async Task<VoiceOption[]> RoomVoicesAsync(VoiceShare share, StoryLanguage language, VoiceOption[] own)
        {
            var room = share.VoiceFor(language.Code);
            if (room == null && share.InRoom && _roomVoiceLooked.Add(language.Code))
            {
                try { await Within(share.RefreshAsync(), RoomVoiceLookMs); }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { if (HypaTrace.Enabled) HypaTrace.Add("voice", $"couldn't look for the room's voice ({e.GetType().Name})"); }
                room = share.VoiceFor(language.Code);
            }
            return room == null ? own : new[] { room }.Concat(own.Where(v => v.ToString() != room.ToString())).ToArray();
        }

        /// <summary>
        /// Puts the clip this device just made in the room, the same bytes it plays. With <paramref name="wait"/> (the story's lines) it
        /// holds the line back for a moment so the other device has the clip when the line starts; a slow upload goes on in the background.
        /// A clip that can't be shared is logged once and the line still plays here: the other device then speaks it itself.
        /// </summary>
        async Task ShareAsync(VoiceShare share, string sk, StoryLanguage language, HypaSpeech speech, bool wait)
        {
            if (!share.InRoom || speech?.AudioBytes == null) return;
            var publish = PublishAsync(share, sk, language, speech);
            if (wait) await Within(publish, PublishWaitMs);
        }

        async Task PublishAsync(VoiceShare share, string sk, StoryLanguage language, HypaSpeech speech)
        {
            try
            {
                var bytes = speech.AudioBytes;
                var data = await HypaAudioPlayer.ToBase64Async(speech, bytes, _life.Token);
                var pick = VoiceLock.Pick(speech);
                await share.PublishAsync(new RoomAudio
                {
                    key = sk, lang = language.Code, mime = string.IsNullOrEmpty(speech.Mime) ? "audio/wav" : speech.Mime,
                    model = pick?.Model ?? speech.Model ?? "", voice = pick?.Voice ?? speech.Voice ?? "", sampleRate = speech.SampleRate, bytes = bytes.Length, data = data,
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Warn($"couldn't share a {language.HypaLabel} line with the room ({e.GetType().Name}); the other player's device will speak it itself"); }
        }

        async Task<bool> Within(Task task, int ms)
        {
            if (task.IsCompleted) return true;
            return await Task.WhenAny(task, Delay(ms, _life.Token)) == task;
        }

        Task<HypaSpeech> Speak(string text, string language, string voice, string model)
        {
            if (SpeakOverride != null) return SpeakOverride(text, language, voice, model, _life.Token);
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

        Task<AudioClip> FetchLineAsync(string text, StoryLanguage language, Use use, CancellationToken ct)
            => FetchOverride != null ? FetchOverride(text, language, ct) : AcquireAsync(text, language, use, ct);

        /// <summary>A line this device says on its own account (a filler, its player's answer, "Now, where was I…"): spoken here, and shared.</summary>
        public Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct) => PrepareCoreAsync(text, language, ct, Use.Own);

        /// <summary>A line of the story. As a circle's guest it is the host's clip, played as it arrives; otherwise it is spoken here and shared.</summary>
        public Task<SpeechLine> PrepareNarrationAsync(string text, StoryLanguage language, CancellationToken ct) => PrepareCoreAsync(text, language, ct, Use.Narration);

        /// <summary>A line another player's device is making (their answer): the clip they share, played as it arrives.</summary>
        public Task<SpeechLine> PrepareSharedAsync(string text, StoryLanguage language, CancellationToken ct) => PrepareCoreAsync(text, language, ct, Use.Relayed);

        static SpeechLine LineOf(string text, AudioClip clip) => clip != null ? new SpeechLine { Text = text, Clip = clip, Seconds = clip.length } : Silent(text);

        async Task<SpeechLine> PrepareCoreAsync(string text, StoryLanguage language, CancellationToken ct, Use use)
        {
            ct.ThrowIfCancellationRequested();
            if (!CanUseProxy && _share == null) return FallbackLine(text, language);
            try
            {
                var clip = await FetchLineAsync(text, language, use, ct);
                return clip != null ? LineOf(text, clip) : FallbackLine(text, language);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception first)
            {
                if (HypaTrace.Enabled) HypaTrace.Add("voice", $"{language.Code} line failed ({first.GetBaseException().Message}); retrying in {RetryDelayMs / 1000f:0.0}s");
                // once more (a failed fetch isn't kept in the cache, so this asks again) before falling back to Tier 4/5; after a
                // pause, since an instant retry of a busy or rate-limited service fails the same way
                try
                {
                    if (RetryDelayMs > 0) await Delay(RetryDelayMs, ct);
                    var clip = await FetchLineAsync(text, language, use, ct);
                    if (clip != null) return LineOf(text, clip);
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

        /// <summary>
        /// The line's clip. One that comes from the room is waited for (<see cref="ReceiveWaitMs"/> for the story's lines,
        /// <see cref="RelayWaitMs"/> for another player's answer, which their device is still asking Hypa for). If it has not come by
        /// then, or could not be played, this device asks for the line itself, in the room's voice, rather than lose it; the room's
        /// clip is still taken if it lands first. Null: no sound (the line plays silently).
        /// </summary>
        async Task<AudioClip> AcquireAsync(string text, StoryLanguage language, Use use, CancellationToken ct)
        {
            var entry = Start(text, language, use);
            if (!entry.Received || CanUseProxy) return await WithCancellation(entry.Task, ct); // the fallback is in the task itself
            // no Hypa here (no proxy): only the room's clip can be played, and a line it never sends plays silently
            try
            {
                var done = await Task.WhenAny(entry.Task, Delay(use == Use.Relayed ? RelayWaitMs : ReceiveWaitMs, ct));
                ct.ThrowIfCancellationRequested();
                if (done == entry.Task) return await entry.Task;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                if (HypaTrace.Enabled) HypaTrace.Add("voice", $"{language.Code} shared line failed ({e.GetBaseException().Message})");
            }
            return null;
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
                if (HypaTrace.Enabled) LogVoice(line.Clip.length);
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

        void LogVoice(float seconds)
        {
            var cam = Camera.main;
            var dist = cam != null && _speech != null ? Vector3.Distance(cam.transform.position, _speech.transform.position) : -1f;
            var active = _speech != null && _speech.gameObject.activeInHierarchy;
            var mic = MicOpen();
            Debug.Log($"Hypa Stories: voice {seconds:0.0}s, {dist:0.0} m away, blend {(_speech != null ? _speech.spatialBlend : 0f):0.00}, source {(active ? "on" : "off")}, mic {(mic ? "open" : "closed")}.");
            if (!active) Debug.LogWarning("Hypa Stories: the storyteller's voice is on a hidden object, so this line cannot be heard.");
            else if (_speech != null && dist > _speech.maxDistance) Debug.LogWarning($"Hypa Stories: you are {dist:0.0} m from the storyteller, past {_speech.maxDistance:0.0} m, so the voice is silent. The camp's own noise can still be heard.");
            if (mic) Debug.LogWarning("Hypa Stories: a microphone is still open, so the phone may cancel the voice.");
        }

        static bool MicOpen()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return false; // Unity's Microphone does not work in a browser
#else
            var devices = Microphone.devices;
            if (devices == null) return false;
            foreach (var d in devices) if (Microphone.IsRecording(d)) return true;
            return false;
#endif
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
