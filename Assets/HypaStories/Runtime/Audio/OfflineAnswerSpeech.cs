using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Offline;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// <see cref="IStorySpeech"/> wrapper that routes online answers to the cloud/Hypa voice (Tiers 1–3),
    /// falling back on offline or cloud failure to strict same-language on-device <see cref="IDeviceTts"/> (Tier 4),
    /// and finally to silent subtitle timing via <see cref="StoryVoice.Silent"/> (Tier 5) when the device
    /// has no TTS engine or no voice for that language.
    /// </summary>
    public sealed class OfflineAnswerSpeech : IStorySpeech
    {
        sealed class OfflineLineMeta
        {
            public string Locale;
        }

        readonly IStorySpeech _online;
        readonly IDeviceTts _deviceTts;
        readonly Func<bool> _useDeviceVoice;
        readonly Action<bool> _onDeviceVoiceChanged;
        readonly Func<double> _clockMs;
        readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
        readonly ConditionalWeakTable<SpeechLine, OfflineLineMeta> _offlineLines = new ConditionalWeakTable<SpeechLine, OfflineLineMeta>();

        CancellationTokenSource _currentPlayCts;
        int _playToken;
        bool _speaking;

        /// <summary>True while an offline/fallback answer is being spoken (or timed silently) so storyteller lip-sync flutter can run.</summary>
        public bool IsSpeaking => _speaking || (_deviceTts != null && _deviceTts.IsSpeaking);

        public OfflineAnswerSpeech(
            IStorySpeech online,
            IDeviceTts deviceTts,
            Func<bool> useDeviceVoice,
            Action<bool> onDeviceVoiceChanged = null,
            Func<double> clockMs = null,
            Func<TimeSpan, CancellationToken, Task> delayAsync = null)
        {
            _online = online;
            _deviceTts = deviceTts;
            _useDeviceVoice = useDeviceVoice ?? (() => false);
            _onDeviceVoiceChanged = onDeviceVoiceChanged;
            _clockMs = clockMs ?? (() => Time.realtimeSinceStartupAsDouble * 1000.0);
            _delayAsync = delayAsync ?? ((d, ct) => HypaCore.HypaAsync.Delay((int)Math.Ceiling(d.TotalMilliseconds), ct));
        }

        public async Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var locale = DeviceTtsLocale.ForLanguageCode(language?.Code);

            if (!_useDeviceVoice())
            {
                _onDeviceVoiceChanged?.Invoke(false);
                if (_online != null)
                {
                    try
                    {
                        var onlineLine = await _online.PrepareAsync(text, language, ct);
                        if (onlineLine != null)
                        {
                            // If cloud TTS fell back to Tier 4 DeviceTts, track it here so PlayAsync uses _deviceTts and updates the UI chip.
                            if (onlineLine.Clip == null && !string.IsNullOrEmpty(onlineLine.DeviceLocale))
                                _offlineLines.Add(onlineLine, new OfflineLineMeta { Locale = onlineLine.DeviceLocale });
                            return onlineLine;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception)
                    {
                        // Cloud prepare failed: fall through to Tier 4 (same-language DeviceTts) -> Tier 5 (Silent).
                    }
                }
            }

            var line = StoryVoice.Silent(text ?? "");
            _offlineLines.Add(line, new OfflineLineMeta { Locale = locale });
            return line;
        }

        public async Task PlayAsync(SpeechLine line, Action<double> onStart, CancellationToken ct)
        {
            if (line == null) return;
            ct.ThrowIfCancellationRequested();

            var hasMeta = _offlineLines.TryGetValue(line, out var meta);
            var isOffline = hasMeta || _useDeviceVoice() || (line.Clip == null && !string.IsNullOrEmpty(line.DeviceLocale));
            if (!isOffline)
            {
                _onDeviceVoiceChanged?.Invoke(false);
                if (_online != null) await _online.PlayAsync(line, onStart, ct);
                return;
            }

            var token = ++_playToken;
            var playCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _currentPlayCts = playCts;
            _speaking = true;

            try
            {
                var locale = meta != null ? meta.Locale : (line.DeviceLocale ?? "");
                var canSpeakDevice = _deviceTts != null
                    && _deviceTts.Available
                    && !string.IsNullOrEmpty(locale)
                    && _deviceTts.SupportsLanguage(locale);

                var onStartFired = false;
                if (canSpeakDevice)
                {
                    _onDeviceVoiceChanged?.Invoke(true);
                    onStartFired = true;
                    onStart?.Invoke(_clockMs());
                    try
                    {
                        await _deviceTts.SpeakAsync(line.Text ?? "", locale, playCts.Token);
                        return;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        // Tier 4 failed: fall through cleanly to Tier 5 silent timing.
                    }
                }

                // Tier 5: silent caption timing (never substitute a different language).
                _onDeviceVoiceChanged?.Invoke(false);
                var seconds = line.Seconds > 0f ? line.Seconds : StoryVoice.Silent(line.Text ?? "").Seconds;
                if (!onStartFired) onStart?.Invoke(_clockMs());
                await _delayAsync(TimeSpan.FromSeconds(seconds), playCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Stopped via SkipCurrent() or StopAll(): resolve cleanly like StoryVoice.PlayAsync.
            }
            finally
            {
                if (token == _playToken)
                {
                    _speaking = false;
                    if (ReferenceEquals(_currentPlayCts, playCts)) _currentPlayCts = null;
                }
                playCts.Dispose();
            }
        }

        public void SkipCurrent()
        {
            var cts = _currentPlayCts;
            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            _deviceTts?.Stop();
            _online?.SkipCurrent();
        }

        public void StopAll()
        {
            _playToken++;
            _speaking = false;
            var cts = _currentPlayCts;
            _currentPlayCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            _deviceTts?.Stop();
            _online?.StopAll();
        }
    }
}
