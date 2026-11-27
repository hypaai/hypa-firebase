using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace HypaCore.Offline
{
    /// <summary>
    /// On-device speech-to-text abstraction used as Tier 4 fallback when offline
    /// (Android SpeechRecognizer with EXTRA_PREFER_OFFLINE, iOS SFSpeechRecognizer with requiresOnDeviceRecognition).
    /// Strictly same-language: callers must check <see cref="SupportsLanguage"/> and never substitute another language.
    /// Quest, WebGL, and the Editor default to unavailable.
    /// </summary>
    public interface IDeviceSpeechRecognizer
    {
        bool Available { get; }
        bool SupportsLanguage(string bcp47Locale);
        Task<string> RecognizeOnceAsync(string bcp47Locale, Action<float> onLevel, Action<string> onPartial, CancellationToken ct);
        void Stop();
        void Cancel();
    }

    /// <summary>Thrown when the requested on-device speech locale pack is missing or unsupported.</summary>
    public sealed class DeviceSpeechLocaleUnavailableException : Exception
    {
        public string Locale { get; }
        public string ErrorCode { get; }

        public DeviceSpeechLocaleUnavailableException(string locale, string errorCode)
            : base($"On-device speech recognition is unavailable for locale '{locale}' ({errorCode}).")
        {
            Locale = locale;
            ErrorCode = errorCode;
        }
    }

    /// <summary>
    /// Pure BCP-47 locale mapping for story language codes.
    /// Never maps African or unknown languages to <c>en-US</c>: returns empty string when unsupported.
    /// </summary>
    public static class DeviceSpeechLocale
    {
        public const string DefaultEnglish = "en-US";

        /// <summary>Maps a Hypa story language code or label (e.g. "yo", "Yorùbá", "pcm", "fr") to its exact BCP-47 locale, or "" if unknown.</summary>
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

        /// <summary>True when <paramref name="bcp47Locale"/> is English (e.g. "en-US", "en-NG", "en").</summary>
        public static bool IsEnglish(string bcp47Locale)
        {
            if (string.IsNullOrWhiteSpace(bcp47Locale)) return false;
            var trimmed = bcp47Locale.Trim();
            return string.Equals(trimmed, "en", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("en-", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("en_", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>True when an error code from Android/iOS indicates the requested locale's offline pack is missing.</summary>
        public static bool IsOfflinePackMissingError(string errorCode)
        {
            if (string.IsNullOrWhiteSpace(errorCode)) return false;
            return string.Equals(errorCode, "language_not_supported", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "language_unavailable", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "offline_pack_missing", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "network_error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(errorCode, "network_timeout", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Global access point for the active <see cref="IDeviceSpeechRecognizer"/>.</summary>
    public static class DeviceSpeechRecognizer
    {
        static IDeviceSpeechRecognizer _override;
        static IDeviceSpeechRecognizer _default;

        public static IDeviceSpeechRecognizer Current => _override ?? (_default ??= CreateDefault());

        /// <summary>Replace the active recognizer (pass null to restore the platform default).</summary>
        public static void Override(IDeviceSpeechRecognizer recognizer) => _override = recognizer;

        static IDeviceSpeechRecognizer CreateDefault()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            return new AndroidDeviceSpeechRecognizer();
#elif UNITY_IOS && !UNITY_EDITOR
            return new IosDeviceSpeechRecognizer();
#else
            return new NoDeviceSpeechRecognizer();
#endif
        }
    }

    /// <summary>Default implementation for platforms without on-device speech recognition (Quest, WebGL, Editor).</summary>
    public sealed class NoDeviceSpeechRecognizer : IDeviceSpeechRecognizer
    {
        public bool Available => false;

        public bool SupportsLanguage(string bcp47Locale) => false;

        public Task<string> RecognizeOnceAsync(string bcp47Locale, Action<float> onLevel, Action<string> onPartial, CancellationToken ct)
            => Task.FromException<string>(new InvalidOperationException("On-device speech recognition is not available on this platform."));

        public void Stop() { }
        public void Cancel() { }
    }

    /// <summary>In-memory fake for EditMode tests and editor simulation.</summary>
    public sealed class FakeDeviceSpeechRecognizer : IDeviceSpeechRecognizer
    {
        public bool Available { get; set; } = true;
        public List<string> RequestedLocales { get; } = new List<string>();
        public int StopCount { get; private set; }
        public int CancelCount { get; private set; }

        /// <summary>Optional allow-list of supported BCP-47 locales. When null, any non-empty locale not in <see cref="UnsupportedLocales"/> is supported.</summary>
        public HashSet<string> SupportedLocales { get; set; }

        /// <summary>Locales that are unsupported and fail with <see cref="DeviceSpeechLocaleUnavailableException"/> (never falls back to English).</summary>
        public HashSet<string> UnsupportedLocales { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Optional custom handler per attempt.</summary>
        public Func<string, Action<float>, Action<string>, CancellationToken, Task<string>> OnRecognize { get; set; }

        /// <summary>Default transcript returned when <see cref="OnRecognize"/> is not set.</summary>
        public string Transcript { get; set; } = "";

        /// <summary>Optional partials emitted before returning <see cref="Transcript"/>.</summary>
        public string[] Partials { get; set; }

        /// <summary>Optional RMS levels emitted before returning <see cref="Transcript"/>.</summary>
        public float[] Levels { get; set; }

        public bool SupportsLanguage(string bcp47Locale)
        {
            if (!Available || string.IsNullOrWhiteSpace(bcp47Locale)) return false;
            var trimmed = bcp47Locale.Trim();
            if (UnsupportedLocales.Contains(trimmed)) return false;
            if (SupportedLocales != null) return SupportedLocales.Contains(trimmed);
            return true;
        }

        public Task<string> RecognizeOnceAsync(string bcp47Locale, Action<float> onLevel, Action<string> onPartial, CancellationToken ct)
        {
            if (!Available)
                return Task.FromException<string>(new InvalidOperationException("On-device speech recognition is unavailable."));

            ct.ThrowIfCancellationRequested();
            var locale = bcp47Locale?.Trim() ?? "";
            RequestedLocales.Add(locale);
            if (!SupportsLanguage(locale))
                return Task.FromException<string>(new DeviceSpeechLocaleUnavailableException(locale, "language_unavailable"));

            if (OnRecognize != null)
                return OnRecognize(locale, onLevel, onPartial, ct);

            if (Levels != null)
            {
                for (var i = 0; i < Levels.Length; i++) onLevel?.Invoke(Levels[i]);
            }
            if (Partials != null)
            {
                for (var i = 0; i < Partials.Length; i++) onPartial?.Invoke(Partials[i]);
            }
            return Task.FromResult(Transcript ?? "");
        }

        public void Stop() => StopCount++;
        public void Cancel() => CancelCount++;
    }

#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
    /// <summary>DontDestroyOnLoad receiver for UnitySendMessage callbacks from native Android/iOS speech plugins.</summary>
    internal sealed class DeviceSpeechCallbackRunner : MonoBehaviour
    {
        public const string ObjectName = "HypaDeviceSpeechCallbackRunner";
        static DeviceSpeechCallbackRunner _instance;

        Action<float> _onLevel;
        Action<string> _onPartial;
        Action<string> _onFinal;
        Action<string> _onError;

        public static DeviceSpeechCallbackRunner Ensure()
        {
            if (_instance != null) return _instance;
            var go = new GameObject(ObjectName);
            go.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<DeviceSpeechCallbackRunner>();
            return _instance;
        }

        public void Bind(Action<float> onLevel, Action<string> onPartial, Action<string> onFinal, Action<string> onError)
        {
            _onLevel = onLevel;
            _onPartial = onPartial;
            _onFinal = onFinal;
            _onError = onError;
        }

        public void Clear()
        {
            _onLevel = null;
            _onPartial = null;
            _onFinal = null;
            _onError = null;
        }

        // Invoked by UnitySendMessage from Android/iOS native plugin.
        public void OnSpeechLevel(string value)
        {
            if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var level))
                _onLevel?.Invoke(Mathf.Clamp01(level));
        }

        public void OnSpeechPartial(string text)
        {
            if (!string.IsNullOrWhiteSpace(text))
                _onPartial?.Invoke(text.Trim());
        }

        public void OnSpeechFinal(string text) => _onFinal?.Invoke(text?.Trim() ?? "");

        public void OnSpeechError(string errorCode) => _onError?.Invoke(errorCode ?? "unknown");
    }
#endif

#if UNITY_ANDROID && !UNITY_EDITOR
    /// <summary>Android on-device speech recognizer backed by <c>ai.hypa.offline.HypaOfflineSpeech</c>.</summary>
    public sealed class AndroidDeviceSpeechRecognizer : IDeviceSpeechRecognizer
    {
        const string PluginClass = "ai.hypa.offline.HypaOfflineSpeech";
        bool? _available;

        public bool Available
        {
            get
            {
                if (_available.HasValue) return _available.Value;
                try
                {
                    using var plugin = new AndroidJavaClass(PluginClass);
                    _available = plugin.CallStatic<bool>("isAvailable");
                }
                catch (Exception e)
                {
                    Debug.LogWarning("Hypa Offline Speech (Android): availability check failed: " + e.Message);
                    _available = false;
                }
                return _available.Value;
            }
        }

        public bool SupportsLanguage(string bcp47Locale)
        {
            if (!Available || string.IsNullOrWhiteSpace(bcp47Locale)) return false;
            try
            {
                using var plugin = new AndroidJavaClass(PluginClass);
                return plugin.CallStatic<bool>("supportsLanguage", bcp47Locale.Trim());
            }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa Offline Speech (Android): supportsLanguage check failed: " + e.Message);
                return false;
            }
        }

        public Task<string> RecognizeOnceAsync(string bcp47Locale, Action<float> onLevel, Action<string> onPartial, CancellationToken ct)
        {
            if (!Available)
                return Task.FromException<string>(new InvalidOperationException("Android on-device speech recognition is not available."));

            var locale = bcp47Locale?.Trim() ?? "";
            if (!SupportsLanguage(locale))
                return Task.FromException<string>(new DeviceSpeechLocaleUnavailableException(locale, "language_unavailable"));

            return AttemptAsync(locale, onLevel, onPartial, ct);
        }

        Task<string> AttemptAsync(string locale, Action<float> onLevel, Action<string> onPartial, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<string>();
            var runner = DeviceSpeechCallbackRunner.Ensure();
            CancellationTokenRegistration reg = default;

            void Finish(Action complete)
            {
                runner.Clear();
                reg.Dispose();
                onLevel?.Invoke(0f);
                complete();
            }

            runner.Bind(
                onLevel,
                onPartial,
                transcript => Finish(() => tcs.TrySetResult(transcript)),
                errorCode => Finish(() =>
                {
                    if (string.Equals(errorCode, "no_match", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(errorCode, "speech_timeout", StringComparison.OrdinalIgnoreCase))
                    {
                        tcs.TrySetResult("");
                    }
                    else if (DeviceSpeechLocale.IsOfflinePackMissingError(errorCode))
                    {
                        tcs.TrySetException(new DeviceSpeechLocaleUnavailableException(locale, errorCode));
                    }
                    else
                    {
                        tcs.TrySetException(new InvalidOperationException($"Android speech recognition failed ({errorCode})."));
                    }
                }));

            if (ct.CanBeCanceled)
            {
                reg = ct.Register(() =>
                {
                    Cancel();
                    Finish(() => tcs.TrySetCanceled(ct));
                });
            }

            try
            {
                using var plugin = new AndroidJavaClass(PluginClass);
                plugin.CallStatic("startListening", DeviceSpeechCallbackRunner.ObjectName, locale);
            }
            catch (Exception e)
            {
                Finish(() => tcs.TrySetException(e));
            }

            return tcs.Task;
        }

        public void Stop()
        {
            try
            {
                using var plugin = new AndroidJavaClass(PluginClass);
                plugin.CallStatic("stopListening");
            }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa Offline Speech (Android): stop failed: " + e.Message);
            }
        }

        public void Cancel()
        {
            try
            {
                using var plugin = new AndroidJavaClass(PluginClass);
                plugin.CallStatic("cancel");
            }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa Offline Speech (Android): cancel failed: " + e.Message);
            }
        }
    }
#endif

#if UNITY_IOS && !UNITY_EDITOR
    /// <summary>iOS on-device speech recognizer backed by <c>HypaOfflineSpeech.mm</c> (SFSpeechRecognizer).</summary>
    public sealed class IosDeviceSpeechRecognizer : IDeviceSpeechRecognizer
    {
        [System.Runtime.InteropServices.DllImport("__Internal")]
        static extern bool HypaOfflineSpeech_IsAvailable();

        [System.Runtime.InteropServices.DllImport("__Internal")]
        static extern int HypaOfflineSpeech_SupportsLanguage(string bcp47Locale);

        [System.Runtime.InteropServices.DllImport("__Internal")]
        static extern void HypaOfflineSpeech_Start(string gameObjectName, string bcp47Locale);

        [System.Runtime.InteropServices.DllImport("__Internal")]
        static extern void HypaOfflineSpeech_Stop();

        [System.Runtime.InteropServices.DllImport("__Internal")]
        static extern void HypaOfflineSpeech_Cancel();

        public bool Available
        {
            get
            {
                try { return HypaOfflineSpeech_IsAvailable(); }
                catch (Exception e)
                {
                    Debug.LogWarning("Hypa Offline Speech (iOS): availability check failed: " + e.Message);
                    return false;
                }
            }
        }

        public bool SupportsLanguage(string bcp47Locale)
        {
            if (!Available || string.IsNullOrWhiteSpace(bcp47Locale)) return false;
            try { return HypaOfflineSpeech_SupportsLanguage(bcp47Locale.Trim()) != 0; }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa Offline Speech (iOS): supportsLanguage check failed: " + e.Message);
                return false;
            }
        }

        public Task<string> RecognizeOnceAsync(string bcp47Locale, Action<float> onLevel, Action<string> onPartial, CancellationToken ct)
        {
            if (!Available)
                return Task.FromException<string>(new InvalidOperationException("iOS on-device speech recognition is not available."));

            var locale = bcp47Locale?.Trim() ?? "";
            if (!SupportsLanguage(locale))
                return Task.FromException<string>(new DeviceSpeechLocaleUnavailableException(locale, "language_unavailable"));

            return AttemptAsync(locale, onLevel, onPartial, ct);
        }

        Task<string> AttemptAsync(string locale, Action<float> onLevel, Action<string> onPartial, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<string>();
            var runner = DeviceSpeechCallbackRunner.Ensure();
            CancellationTokenRegistration reg = default;

            void Finish(Action complete)
            {
                runner.Clear();
                reg.Dispose();
                onLevel?.Invoke(0f);
                complete();
            }

            runner.Bind(
                onLevel,
                onPartial,
                transcript => Finish(() => tcs.TrySetResult(transcript)),
                errorCode => Finish(() =>
                {
                    if (string.Equals(errorCode, "no_match", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(errorCode, "speech_timeout", StringComparison.OrdinalIgnoreCase))
                    {
                        tcs.TrySetResult("");
                    }
                    else if (DeviceSpeechLocale.IsOfflinePackMissingError(errorCode))
                    {
                        tcs.TrySetException(new DeviceSpeechLocaleUnavailableException(locale, errorCode));
                    }
                    else
                    {
                        tcs.TrySetException(new InvalidOperationException($"iOS speech recognition failed ({errorCode})."));
                    }
                }));

            if (ct.CanBeCanceled)
            {
                reg = ct.Register(() =>
                {
                    Cancel();
                    Finish(() => tcs.TrySetCanceled(ct));
                });
            }

            try
            {
                HypaOfflineSpeech_Start(DeviceSpeechCallbackRunner.ObjectName, locale);
            }
            catch (Exception e)
            {
                Finish(() => tcs.TrySetException(e));
            }

            return tcs.Task;
        }

        public void Stop()
        {
            try { HypaOfflineSpeech_Stop(); }
            catch (Exception e) { Debug.LogWarning("Hypa Offline Speech (iOS): stop failed: " + e.Message); }
        }

        public void Cancel()
        {
            try { HypaOfflineSpeech_Cancel(); }
            catch (Exception e) { Debug.LogWarning("Hypa Offline Speech (iOS): cancel failed: " + e.Message); }
        }
    }
#endif
}
