using System;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Offline;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// Routes voice questions to the online <see cref="IListener"/> when connected, and to the platform's
    /// on-device <see cref="IDeviceSpeechRecognizer"/> when offline. On platforms without on-device STT
    /// (Quest, WebGL, Editor), offline <see cref="Listen"/> throws <see cref="InvalidOperationException"/>
    /// so <see cref="AskFlow"/> falls back to suggested questions (and WebGL can show <see cref="WebInput"/>).
    /// </summary>
    public sealed class HybridListener : IListener, IPartialListener
    {
        readonly IListener _online;
        readonly IDeviceSpeechRecognizer _onDevice;
        readonly Func<bool> _isOnline;
        readonly Func<double> _clockMs;
        Action<string> _partial;

        public IWebQuestionInput WebInput { get; }

        public HybridListener(
            IListener online,
            IDeviceSpeechRecognizer onDevice,
            Func<bool> isOnline,
            IWebQuestionInput webInput = null,
            Func<double> clockMs = null)
        {
            _online = online;
            _onDevice = onDevice;
            _isOnline = isOnline ?? (() => true);
            WebInput = webInput;
            _clockMs = clockMs ?? (() => Time.realtimeSinceStartupAsDouble * 1000.0);
        }

        public void SetPartialHandler(Action<string> handler)
        {
            _partial = handler;
            if (_online is IPartialListener partialOnline)
                partialOnline.SetPartialHandler(handler);
        }

        public IListenSession Listen(StoryLanguage language, Action<float> onLevel)
        {
            if (_isOnline())
            {
                if (_online == null)
                    throw new InvalidOperationException("Online speech listener is not configured.");
                return _online.Listen(language, onLevel);
            }

            return ListenOnDevice(language, onLevel)
                ?? throw new InvalidOperationException("Offline speech recognition is unavailable for this language on this device.");
        }

        internal IListenSession ListenOnDevice(StoryLanguage language, Action<float> onLevel)
        {
            var locale = DeviceSpeechLocale.ForLanguageCode(language?.Code);
            if (_onDevice != null && _onDevice.Available && !string.IsNullOrEmpty(locale) && _onDevice.SupportsLanguage(locale))
            {
                return new OnDeviceSession(_onDevice, locale, onLevel, _partial, _clockMs);
            }

            return null;
        }

        sealed class OnDeviceSession : IListenSession
        {
            readonly IDeviceSpeechRecognizer _recognizer;
            readonly CancellationTokenSource _cts = new CancellationTokenSource();
            readonly TaskCompletionSource<ListenResult> _result = new TaskCompletionSource<ListenResult>();
            readonly Func<double> _clockMs;
            readonly Action<float> _onLevel;
            float _peak;
            double _tEnd;
            bool _stopped;
            bool _cancelled;

            public Task<ListenResult> Result => _result.Task;

            public OnDeviceSession(
                IDeviceSpeechRecognizer recognizer,
                string bcp47Locale,
                Action<float> onLevel,
                Action<string> onPartial,
                Func<double> clockMs)
            {
                _recognizer = recognizer;
                _onLevel = onLevel;
                _clockMs = clockMs;
                _ = RunAsync(bcp47Locale, onPartial);
            }

            async Task RunAsync(string bcp47Locale, Action<string> onPartial)
            {
                try
                {
                    var transcript = await _recognizer.RecognizeOnceAsync(
                        bcp47Locale,
                        level =>
                        {
                            if (_cancelled) return;
                            if (level > _peak) _peak = level;
                            _onLevel?.Invoke(level);
                        },
                        partial =>
                        {
                            if (!_cancelled) onPartial?.Invoke(partial);
                        },
                        _cts.Token);

                    if (_cancelled) return;

                    var now = _clockMs();
                    var tEnd = _tEnd > 0.0 ? _tEnd : now;
                    var clean = transcript?.Trim() ?? "";
                    _onLevel?.Invoke(0f);
                    _result.TrySetResult(new ListenResult
                    {
                        Transcript = clean,
                        TEnd = tEnd,
                        TTranscript = now,
                        Peak = _peak,
                        Spoke = !string.IsNullOrEmpty(clean),
                        Typed = false,
                    });
                }
                catch (OperationCanceledException)
                {
                    // Cancelled via Cancel(): leave Result unresolved so a picked question wins cleanly.
                }
                catch (Exception e)
                {
                    if (!_cancelled)
                    {
                        _onLevel?.Invoke(0f);
                        _result.TrySetException(e);
                    }
                }
            }

            public void Stop()
            {
                if (_stopped || _cancelled) return;
                _stopped = true;
                _tEnd = _clockMs();
                _recognizer.Stop();
            }

            public void Cancel()
            {
                if (_cancelled) return;
                _cancelled = true;
                _onLevel?.Invoke(0f);
                _cts.Cancel();
                _recognizer.Cancel();
                _cts.Dispose();
            }
        }
    }
}
