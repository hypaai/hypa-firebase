using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
#if (UNITY_IOS || UNITY_WEBGL) && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace HypaCore.Offline
{
    /// <summary>
    /// On-device text-to-speech used as Tier 4 fallback when offline or when cloud TTS fails
    /// (Android TextToSpeech, iOS AVSpeechSynthesizer, Web speechSynthesis).
    /// Strictly same-language: callers must check <see cref="SupportsLanguage"/> and never substitute another language.
    /// </summary>
    public interface IDeviceTts
    {
        /// <summary>True when this platform has an operational on-device TTS engine.</summary>
        bool Available { get; }

        /// <summary>True while an utterance is actively being spoken.</summary>
        bool IsSpeaking { get; }

        /// <summary>True only when the on-device TTS engine has a voice for <paramref name="bcp47Locale"/> (strict same-language).</summary>
        bool SupportsLanguage(string bcp47Locale);

        /// <summary>Speaks <paramref name="text"/> in the requested BCP-47 locale, resolving when finished or stopped.</summary>
        Task SpeakAsync(string text, string bcp47Locale, CancellationToken ct);

        /// <summary>Immediately stops any utterance currently being spoken.</summary>
        void Stop();
    }

    /// <summary>
    /// Maps Hypa story language codes to their exact BCP-47 locales for on-device TTS.
    /// Never maps African or unknown languages to <c>en-US</c>: returns empty string when unsupported.
    /// </summary>
    public static class DeviceTtsLocale
    {
        public const string Default = "en-US";

        public static string ForLanguageCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return "";
            switch (code.Trim().ToLowerInvariant())
            {
                case "en":
                case "english":
                    return "en-US";
                case "fr":
                case "french":
                case "français":
                case "francais":
                    return "fr-FR";
                case "es":
                case "spanish":
                case "español":
                case "espanol":
                    return "es-ES";
                case "sw":
                case "swahili":
                case "kiswahili":
                    return "sw-KE";
                case "ha":
                case "hausa":
                    return "ha-NG";
                case "ig":
                case "igbo":
                    return "ig-NG";
                case "yo":
                case "yoruba":
                case "yorùbá":
                    return "yo-NG";
                case "pcm":
                case "pidgin":
                case "nigerian pidgin":
                    return "pcm-NG";
                default:
                    return "";
            }
        }
    }

    /// <summary>Global access point for the active platform's <see cref="IDeviceTts"/>, with test override.</summary>
    public static class DeviceTts
    {
        static IDeviceTts _current;

        public static IDeviceTts Current => _current ?? (_current = Create());

        /// <summary>Replaces <see cref="Current"/> for unit tests. Pass null to restore the platform default.</summary>
        public static void Override(IDeviceTts tts) => _current = tts;

        static IDeviceTts Create()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            return new AndroidDeviceTts();
#elif UNITY_IOS && !UNITY_EDITOR
            return new IosDeviceTts();
#elif UNITY_WEBGL && !UNITY_EDITOR
            return new WebDeviceTts();
#else
            return new NoDeviceTts();
#endif
        }
    }

    /// <summary>Fallback for Editor or platforms without an on-device TTS engine (e.g. Meta Quest without TTS).</summary>
    public sealed class NoDeviceTts : IDeviceTts
    {
        public bool Available => false;
        public bool IsSpeaking => false;
        public bool SupportsLanguage(string bcp47Locale) => false;

        public Task SpeakAsync(string text, string bcp47Locale, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
            return Task.CompletedTask;
        }

        public void Stop() { }
    }

    /// <summary>Controllable in-memory <see cref="IDeviceTts"/> for EditMode and PlayMode unit tests.</summary>
    public sealed class FakeDeviceTts : IDeviceTts
    {
        TaskCompletionSource<bool> _pending;
        CancellationTokenRegistration _ctReg;

        public bool Available { get; set; } = true;
        public bool IsSpeaking { get; private set; }

        /// <summary>
        /// BCP-47 locales supported by this fake device engine. Defaults to <c>en-US</c>, <c>fr-FR</c>, <c>es-ES</c>.
        /// Set to <c>null</c> to treat any non-empty locale as supported.
        /// </summary>
        public HashSet<string> SupportedLocales { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "en-US",
            "fr-FR",
            "es-ES",
        };

        /// <summary>When true (default), <see cref="SpeakAsync"/> completes immediately. Set false to hold in-flight until <see cref="CompleteCurrent"/> or <see cref="Stop"/>.</summary>
        public bool AutoComplete { get; set; } = true;

        /// <summary>When set, <see cref="SpeakAsync"/> fails with this exception to simulate native TTS errors.</summary>
        public Exception SpeakException { get; set; }

        public readonly List<(string Text, string Locale)> Spoken = new List<(string Text, string Locale)>();
        public int StopCount { get; private set; }
        public string LastText => Spoken.Count > 0 ? Spoken[Spoken.Count - 1].Text : null;
        public string LastLocale => Spoken.Count > 0 ? Spoken[Spoken.Count - 1].Locale : null;

        public bool SupportsLanguage(string bcp47Locale)
        {
            if (!Available || string.IsNullOrWhiteSpace(bcp47Locale)) return false;
            if (SupportedLocales == null) return true;
            return SupportedLocales.Contains(bcp47Locale.Trim());
        }

        public Task SpeakAsync(string text, string bcp47Locale, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
            if (!Available || !SupportsLanguage(bcp47Locale)) return Task.CompletedTask;
            if (SpeakException != null) return Task.FromException(SpeakException);

            FinishPending(false, default);
            Spoken.Add((text ?? "", bcp47Locale.Trim()));

            if (AutoComplete) return Task.CompletedTask;

            IsSpeaking = true;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = tcs;
            if (ct.CanBeCanceled)
            {
                _ctReg = ct.Register(() =>
                {
                    StopCount++;
                    FinishPending(true, ct);
                });
            }
            return tcs.Task;
        }

        /// <summary>Completes an in-flight <see cref="SpeakAsync"/> call when <see cref="AutoComplete"/> is false.</summary>
        public void CompleteCurrent() => FinishPending(false, default);

        public void Stop()
        {
            StopCount++;
            FinishPending(false, default);
        }

        void FinishPending(bool cancelled, CancellationToken ct)
        {
            var tcs = _pending;
            _pending = null;
            _ctReg.Dispose();
            _ctReg = default;
            IsSpeaking = false;
            if (tcs == null) return;
            if (cancelled) tcs.TrySetCanceled(ct);
            else tcs.TrySetResult(true);
        }
    }

#if (UNITY_ANDROID || UNITY_IOS || UNITY_WEBGL) && !UNITY_EDITOR
    /// <summary>
    /// Persistent main-thread receiver for native/WebGL <c>UnitySendMessage</c> TTS callbacks.
    /// </summary>
    internal sealed class DeviceTtsCallbackReceiver : MonoBehaviour
    {
        public const string ObjectName = "HypaDeviceTtsReceiver";

        static DeviceTtsCallbackReceiver _instance;

        public event Action<bool> ReadyChanged;
        public event Action<string> Started;
        public event Action<string> Done;
        public event Action<string, string> Failed;

        public static DeviceTtsCallbackReceiver Ensure()
        {
            if (_instance != null) return _instance;
            var go = new GameObject(ObjectName);
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<DeviceTtsCallbackReceiver>();
            return _instance;
        }

        // Called via UnitySendMessage(ObjectName, "OnTtsReady", "1" | "0")
        void OnTtsReady(string payload)
        {
            var ready = payload == "1" || string.Equals(payload, "true", StringComparison.OrdinalIgnoreCase);
            ReadyChanged?.Invoke(ready);
        }

        // Called via UnitySendMessage(ObjectName, "OnTtsStart", utteranceId)
        void OnTtsStart(string utteranceId) => Started?.Invoke(utteranceId ?? "");

        // Called via UnitySendMessage(ObjectName, "OnTtsDone", utteranceId)
        void OnTtsDone(string utteranceId) => Done?.Invoke(utteranceId ?? "");

        // Called via UnitySendMessage(ObjectName, "OnTtsError", "utteranceId|reason")
        void OnTtsError(string payload)
        {
            payload = payload ?? "";
            var sep = payload.IndexOf('|');
            var id = sep >= 0 ? payload.Substring(0, sep) : payload;
            var reason = sep >= 0 && sep + 1 < payload.Length ? payload.Substring(sep + 1) : "error";
            Failed?.Invoke(id, reason);
        }
    }
#endif

#if UNITY_ANDROID && !UNITY_EDITOR
    /// <summary>Android <c>TextToSpeech</c> bridge via <c>ai.hypa.offline.HypaDeviceTts</c>.</summary>
    public sealed class AndroidDeviceTts : IDeviceTts
    {
        const string JavaClassName = "ai.hypa.offline.HypaDeviceTts";

        readonly AndroidJavaClass _java;
        readonly DeviceTtsCallbackReceiver _receiver;
        bool _ready;
        bool _initAttempted;
        int _seq;
        string _activeId;
        TaskCompletionSource<bool> _pending;
        CancellationTokenRegistration _ctReg;

        public bool Available
        {
            get
            {
                if (_java == null) return false;
                if (_ready) return true;
                try
                {
                    _ready = _java.CallStatic<bool>("isAvailable");
                    return _ready;
                }
                catch
                {
                    return false;
                }
            }
        }

        public bool IsSpeaking => _pending != null && !_pending.Task.IsCompleted;

        public bool SupportsLanguage(string bcp47Locale)
        {
            if (!_initAttempted || !Available || string.IsNullOrWhiteSpace(bcp47Locale)) return false;
            try { return _java.CallStatic<bool>("supportsLanguage", bcp47Locale.Trim()); }
            catch { return false; }
        }

        public AndroidDeviceTts()
        {
            try
            {
                _receiver = DeviceTtsCallbackReceiver.Ensure();
                _receiver.ReadyChanged += OnReady;
                _receiver.Done += OnDone;
                _receiver.Failed += OnFailed;

                _java = new AndroidJavaClass(JavaClassName);
                using (var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"))
                {
                    if (activity != null)
                    {
                        _initAttempted = true;
                        _java.CallStatic("init", activity, DeviceTtsCallbackReceiver.ObjectName);
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa DeviceTts (Android): unavailable (" + e.GetType().Name + ")");
                _ready = false;
                _java = null;
            }
        }

        public Task SpeakAsync(string text, string bcp47Locale, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
            if (!_initAttempted || !Available || string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(bcp47Locale))
                return Task.CompletedTask;

            var locale = bcp47Locale.Trim();
            if (!SupportsLanguage(locale)) return Task.CompletedTask;

            ResolveActive(false, default);

            var id = "a" + Interlocked.Increment(ref _seq);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeId = id;
            _pending = tcs;

            if (ct.CanBeCanceled)
            {
                _ctReg = ct.Register(() =>
                {
                    StopNative();
                    ResolveActive(true, ct);
                });
            }

            try
            {
                var started = _java.CallStatic<bool>("speak", id, text, locale);
                if (!started) ResolveActive(false, default);
            }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa DeviceTts (Android): speak failed (" + e.GetType().Name + ")");
                ResolveActive(false, default);
            }

            return tcs.Task;
        }

        public void Stop()
        {
            StopNative();
            ResolveActive(false, default);
        }

        void StopNative()
        {
            if (_java == null) return;
            try { _java.CallStatic("stop"); }
            catch { /* ignore native teardown errors */ }
        }

        void OnReady(bool available) => _ready = available;

        void OnDone(string id)
        {
            if (id == _activeId) ResolveActive(false, default);
        }

        void OnFailed(string id, string reason)
        {
            Debug.LogWarning($"Hypa DeviceTts (Android): utterance {id} failed ({reason})");
            if (string.IsNullOrEmpty(id) || id == _activeId) ResolveActive(false, default);
        }

        void ResolveActive(bool cancelled, CancellationToken ct)
        {
            var tcs = _pending;
            _pending = null;
            _activeId = null;
            _ctReg.Dispose();
            _ctReg = default;
            if (tcs == null) return;
            if (cancelled) tcs.TrySetCanceled(ct);
            else tcs.TrySetResult(true);
        }
    }
#endif

#if UNITY_IOS && !UNITY_EDITOR
    /// <summary>iOS <c>AVSpeechSynthesizer</c> bridge via <c>HypaDeviceTts.mm</c>.</summary>
    public sealed class IosDeviceTts : IDeviceTts
    {
        [DllImport("__Internal")] static extern void HypaDeviceTts_Init(string callbackObject);
        [DllImport("__Internal")] static extern bool HypaDeviceTts_IsAvailable();
        [DllImport("__Internal")] static extern bool HypaDeviceTts_SupportsLanguage(string bcp47Locale);
        [DllImport("__Internal")] static extern bool HypaDeviceTts_Speak(string utteranceId, string text, string bcp47Locale);
        [DllImport("__Internal")] static extern void HypaDeviceTts_Stop();

        readonly DeviceTtsCallbackReceiver _receiver;
        int _seq;
        string _activeId;
        TaskCompletionSource<bool> _pending;
        CancellationTokenRegistration _ctReg;

        public bool Available
        {
            get
            {
                try { return HypaDeviceTts_IsAvailable(); }
                catch { return false; }
            }
        }

        public bool IsSpeaking => _pending != null && !_pending.Task.IsCompleted;

        public bool SupportsLanguage(string bcp47Locale)
        {
            if (!Available || string.IsNullOrWhiteSpace(bcp47Locale)) return false;
            try { return HypaDeviceTts_SupportsLanguage(bcp47Locale.Trim()); }
            catch { return false; }
        }

        public IosDeviceTts()
        {
            try
            {
                _receiver = DeviceTtsCallbackReceiver.Ensure();
                _receiver.Done += OnDone;
                _receiver.Failed += OnFailed;
                HypaDeviceTts_Init(DeviceTtsCallbackReceiver.ObjectName);
            }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa DeviceTts (iOS): init failed (" + e.GetType().Name + ")");
            }
        }

        public Task SpeakAsync(string text, string bcp47Locale, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
            if (!Available || string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(bcp47Locale))
                return Task.CompletedTask;

            var locale = bcp47Locale.Trim();
            if (!SupportsLanguage(locale)) return Task.CompletedTask;

            ResolveActive(false, default);

            var id = "i" + Interlocked.Increment(ref _seq);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeId = id;
            _pending = tcs;

            if (ct.CanBeCanceled)
            {
                _ctReg = ct.Register(() =>
                {
                    StopNative();
                    ResolveActive(true, ct);
                });
            }

            try
            {
                var started = HypaDeviceTts_Speak(id, text, locale);
                if (!started) ResolveActive(false, default);
            }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa DeviceTts (iOS): speak failed (" + e.GetType().Name + ")");
                ResolveActive(false, default);
            }

            return tcs.Task;
        }

        public void Stop()
        {
            StopNative();
            ResolveActive(false, default);
        }

        static void StopNative()
        {
            try { HypaDeviceTts_Stop(); }
            catch { /* ignore */ }
        }

        void OnDone(string id)
        {
            if (id == _activeId) ResolveActive(false, default);
        }

        void OnFailed(string id, string reason)
        {
            Debug.LogWarning($"Hypa DeviceTts (iOS): utterance {id} failed ({reason})");
            if (string.IsNullOrEmpty(id) || id == _activeId) ResolveActive(false, default);
        }

        void ResolveActive(bool cancelled, CancellationToken ct)
        {
            var tcs = _pending;
            _pending = null;
            _activeId = null;
            _ctReg.Dispose();
            _ctReg = default;
            if (tcs == null) return;
            if (cancelled) tcs.TrySetCanceled(ct);
            else tcs.TrySetResult(true);
        }
    }
#endif

#if UNITY_WEBGL && !UNITY_EDITOR
    /// <summary>WebGL <c>window.speechSynthesis</c> bridge via <c>HypaDeviceTts.jslib</c>.</summary>
    public sealed class WebDeviceTts : IDeviceTts
    {
        [DllImport("__Internal")] static extern void HypaDeviceTts_Init(string callbackObject);
        [DllImport("__Internal")] static extern int HypaDeviceTts_IsAvailable();
        [DllImport("__Internal")] static extern int HypaDeviceTts_SupportsLanguage(string bcp47Locale);
        [DllImport("__Internal")] static extern int HypaDeviceTts_Speak(string utteranceId, string text, string bcp47Locale);
        [DllImport("__Internal")] static extern void HypaDeviceTts_Stop();

        readonly DeviceTtsCallbackReceiver _receiver;
        int _seq;
        string _activeId;
        TaskCompletionSource<bool> _pending;
        CancellationTokenRegistration _ctReg;

        public bool Available
        {
            get
            {
                try { return HypaDeviceTts_IsAvailable() != 0; }
                catch { return false; }
            }
        }

        public bool IsSpeaking => _pending != null && !_pending.Task.IsCompleted;

        public bool SupportsLanguage(string bcp47Locale)
        {
            if (!Available || string.IsNullOrWhiteSpace(bcp47Locale)) return false;
            try { return HypaDeviceTts_SupportsLanguage(bcp47Locale.Trim()) != 0; }
            catch { return false; }
        }

        public WebDeviceTts()
        {
            try
            {
                _receiver = DeviceTtsCallbackReceiver.Ensure();
                _receiver.Done += OnDone;
                _receiver.Failed += OnFailed;
                HypaDeviceTts_Init(DeviceTtsCallbackReceiver.ObjectName);
            }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa DeviceTts (WebGL): init failed (" + e.GetType().Name + ")");
            }
        }

        public Task SpeakAsync(string text, string bcp47Locale, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
            if (!Available || string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(bcp47Locale))
                return Task.CompletedTask;

            var locale = bcp47Locale.Trim();
            if (!SupportsLanguage(locale)) return Task.CompletedTask;

            ResolveActive(false, default);

            var id = "w" + Interlocked.Increment(ref _seq);
            var tcs = new TaskCompletionSource<bool>();
            _activeId = id;
            _pending = tcs;

            if (ct.CanBeCanceled)
            {
                _ctReg = ct.Register(() =>
                {
                    StopNative();
                    ResolveActive(true, ct);
                });
            }

            try
            {
                var started = HypaDeviceTts_Speak(id, text, locale) != 0;
                if (!started) ResolveActive(false, default);
            }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa DeviceTts (WebGL): speak failed (" + e.GetType().Name + ")");
                ResolveActive(false, default);
            }

            return tcs.Task;
        }

        public void Stop()
        {
            StopNative();
            ResolveActive(false, default);
        }

        static void StopNative()
        {
            try { HypaDeviceTts_Stop(); }
            catch { /* ignore */ }
        }

        void OnDone(string id)
        {
            if (id == _activeId) ResolveActive(false, default);
        }

        void OnFailed(string id, string reason)
        {
            Debug.LogWarning($"Hypa DeviceTts (WebGL): utterance {id} failed ({reason})");
            if (string.IsNullOrEmpty(id) || id == _activeId) ResolveActive(false, default);
        }

        void ResolveActive(bool cancelled, CancellationToken ct)
        {
            var tcs = _pending;
            _pending = null;
            _activeId = null;
            _ctReg.Dispose();
            _ctReg = default;
            if (tcs == null) return;
            if (cancelled) tcs.TrySetCanceled(ct);
            else tcs.TrySetResult(true);
        }
    }
#endif
}
