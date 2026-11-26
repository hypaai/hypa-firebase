using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Offline;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// <see cref="IStorySpeech"/> wrapper that routes online answers to the cloud/Hypa voice
    /// and offline answers to the device's built-in <see cref="IDeviceTts"/> (or silent subtitle
    /// timing via <see cref="StoryVoice.Silent"/> when the device has no TTS engine, e.g. Quest).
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

        /// <summary>True while an offline answer is being spoken (or timed silently) so storyteller lip-sync flutter can run.</summary>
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
            _delayAsync = delayAsync ?? ((d, ct) => Task.Delay(d, ct));
        }

        public Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<SpeechLine>(ct);

            if (!_useDeviceVoice())
            {
                _onDeviceVoiceChanged?.Invoke(false);
                if (_online != null) return _online.PrepareAsync(text, language, ct);
                return Task.FromResult(StoryVoice.Silent(text ?? ""));
            }

            var line = StoryVoice.Silent(text ?? "");
            _offlineLines.Add(line, new OfflineLineMeta
            {
                Locale = DeviceTtsLocale.ForLanguageCode(language?.Code),
            });
            return Task.FromResult(line);
        }

        public async Task PlayAsync(SpeechLine line, Action<double> onStart, CancellationToken ct)
        {
            if (line == null) return;
            ct.ThrowIfCancellationRequested();

            var isOffline = _offlineLines.TryGetValue(line, out var meta) || _useDeviceVoice();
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
                if (_deviceTts != null && _deviceTts.Available)
                {
                    _onDeviceVoiceChanged?.Invoke(true);
                    onStart?.Invoke(_clockMs());
                    var locale = meta != null ? meta.Locale : DeviceTtsLocale.Default;
                    await _deviceTts.SpeakAsync(line.Text ?? "", locale, playCts.Token);
                }
                else
                {
                    _onDeviceVoiceChanged?.Invoke(false);
                    var seconds = line.Seconds > 0f ? line.Seconds : StoryVoice.Silent(line.Text ?? "").Seconds;
                    onStart?.Invoke(_clockMs());
                    await _delayAsync(TimeSpan.FromSeconds(seconds), playCts.Token);
                }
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
