using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HypaCore;
using HypaCore.Hybrid;
using HypaCore.Offline;
using NUnit.Framework;
using UnityEngine;

namespace HypaStories.Tests
{
    /// <summary>
    /// End-to-end integration tests wiring all HYP-207 (G12) components together:
    /// FileOfflineAudioStore -> OfflineAudioStoreAdapter -> StoryOfflineDownloader -> StoryVoice ->
    /// OfflineSettingsController -> HybridListener -> OfflineAnswerSpeech -> FakeNetworkMonitor.
    /// </summary>
    public sealed class OfflineEndToEndTests
    {
        string _tempRoot;
        GameObject _voiceGo;

        [SetUp]
        public void SetUp()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "hypa_g12_e2e_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
            _voiceGo = new GameObject("E2EStoryVoice");
        }

        [TearDown]
        public void TearDown()
        {
            if (_voiceGo != null) UnityEngine.Object.DestroyImmediate(_voiceGo);
            try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
        }

        static byte[] MakeWavBytes()
        {
            var samples = new float[1600]; // 0.1 s at 16 kHz
            for (var i = 0; i < samples.Length; i++) samples[i] = Mathf.Sin(i * 0.1f) * 0.2f;
            return WavEncoder.Encode16(samples, samples.Length, 1, 16000);
        }

        sealed class FakeProxyTts : IOfflineTtsClient
        {
            readonly byte[] _wav;
            public int Calls;
            public FakeProxyTts(byte[] wav) { _wav = wav; }

            public Task<TtsResponse> TtsAsync(TtsRequest request, CancellationToken ct)
            {
                Calls++;
                return Task.FromResult(new TtsResponse
                {
                    audioBase64 = Convert.ToBase64String(_wav),
                    mime = "audio/wav",
                    sampleRate = 16000,
                    route = new ProxyRoute { provider = "hypa", model = "hypa/yoruba-v1", voice = "ade" },
                });
            }

            public Task<byte[]> DownloadAudioAsync(string audioUrl, CancellationToken ct)
                => Task.FromResult(_wav);
        }

        [Test]
        public void DownloadYorubaStory_GoOffline_PlaysFromDisk_DeletesFromSettings()
        {
            var wav = MakeWavBytes();
            var store = new FileOfflineAudioStore(_tempRoot, maxBytes: 5 * 1024 * 1024);
            var adapter = new OfflineAudioStoreAdapter(store);
            var fakeTts = new FakeProxyTts(wav);
            var downloader = new StoryOfflineDownloader(adapter, fakeTts);
            var network = new FakeNetworkMonitor(initialOnline: true);

            var story = new StoryInfo
            {
                Id = "seven-hot-stones",
                Title = "Seven Hot Stones",
                Timeline = new StoryTimeline
                {
                    Captions = new[]
                    {
                        new Caption { Id = "l1", At = 0f, Until = 2f, Text = "Long ago", Tr = new Dictionary<string, string> { ["yo"] = "Ní ayé àtijọ́" } },
                        new Caption { Id = "l2", At = 2f, Until = 4f, Text = "Seven stones", Tr = new Dictionary<string, string> { ["yo"] = "Òkúta méje" } },
                    },
                },
            };
            var yo = StoryLanguages.Find("yo");

            // 1. Download while online
            var state = downloader.DownloadAsync(story, yo).GetAwaiter().GetResult();
            Assert.AreEqual(OfflineDownloadStatus.Downloaded, state.Status);
            Assert.AreEqual(2, fakeTts.Calls);
            Assert.IsTrue(File.Exists(Path.Combine(_tempRoot, "offline", "seven-hot-stones", "yo", "manifest.json")));

            // 2. Go offline and play via StoryVoice with network throwing if touched
            network.SetOnline(false);
            var voice = _voiceGo.AddComponent<StoryVoice>();
            voice.Init(_voiceGo.transform);
            voice.StoryId = story.Id;
            voice.PersistentCache = adapter;
            voice.IsOffline = () => !network.IsOnline;
            voice.TtsHandler = (_, __) => throw new InvalidOperationException("Network must not be called offline!");

            var line1 = voice.PrepareAsync("Ní ayé àtijọ́", yo, CancellationToken.None, "l1").GetAwaiter().GetResult();
            var line2 = voice.PrepareAsync("Òkúta méje", yo, CancellationToken.None, "l2").GetAwaiter().GetResult();
            Assert.IsNotNull(line1.Clip, "Downloaded Yoruba line 1 should play from disk cache offline.");
            Assert.IsNotNull(line2.Clip, "Downloaded Yoruba line 2 should play from disk cache offline.");

            // 3. Auto-cached filler line (no lineId) persists via deterministic hash key
            adapter.SaveAsync(story.Id, yo.Code, null, "Hmmm, ìbéèrè tó dára nìyẹn…", "hypa/yoruba-v1", "ade", wav, "audio/wav", CancellationToken.None)
                .GetAwaiter().GetResult();
            var filler = voice.PrepareAsync("Hmmm, ìbéèrè tó dára nìyẹn…", yo, CancellationToken.None, null).GetAwaiter().GetResult();
            Assert.IsNotNull(filler.Clip, "Auto-cached filler line without explicit lineId should play offline.");

            // 4. Inspect and delete via OfflineSettingsController
            var settings = new OfflineSettingsController(adapter);
            settings.RefreshAsync().GetAwaiter().GetResult();
            Assert.Greater(settings.UsedBytes, 0L);
            Assert.AreEqual(1, settings.Items.Count);
            Assert.AreEqual("seven-hot-stones", settings.Items[0].StoryId);
            Assert.AreEqual("yo", settings.Items[0].LangCode);

            settings.DeleteAsync("seven-hot-stones", "yo").GetAwaiter().GetResult();
            Assert.AreEqual(0L, settings.UsedBytes);
            Assert.IsTrue(settings.IsEmpty);

            // 5. Downloader refreshes from disk -> NotDownloaded, and StoryVoice falls back to silent offline
            var refreshed = downloader.RefreshStatusAsync("seven-hot-stones", "yo").GetAwaiter().GetResult();
            Assert.AreEqual(OfflineDownloadStatus.NotDownloaded, refreshed.Status);

            voice.NewSession();
            var silentLine = voice.PrepareAsync("Ní ayé àtijọ́", yo, CancellationToken.None, "l1").GetAwaiter().GetResult();
            Assert.IsNull(silentLine.Clip, "After deletion while offline, StoryVoice must fall back cleanly to silent.");
        }

        [Test]
        public void OfflineQuestion_AndroidStyleSttFallback_AndDeviceTtsAnswer()
        {
            var network = new FakeNetworkMonitor(initialOnline: false);
            var stt = new FakeDeviceSpeechRecognizer { Transcript = "Who is Auta?" };
            stt.UnsupportedLocales.Add("yo-NG"); // Yoruba offline pack unavailable -> falls back to en-US

            var listener = new HybridListener(online: null, onDevice: stt, isOnline: () => network.IsOnline);
            var yo = StoryLanguages.Find("yo");

            var session = listener.Listen(yo, _ => { });
            var heard = session.Result.GetAwaiter().GetResult();
            Assert.AreEqual("Who is Auta?", heard.Transcript);
            CollectionAssert.AreEqual(new[] { "yo-NG", "en-US" }, stt.RequestedLocales);

            var deviceTts = new FakeDeviceTts { Available = true, AutoComplete = true };
            bool? deviceVoiceLabel = null;
            var answerSpeech = new OfflineAnswerSpeech(
                online: null,
                deviceTts: deviceTts,
                useDeviceVoice: () => !network.IsOnline,
                onDeviceVoiceChanged: active => deviceVoiceLabel = active);

            var prepared = answerSpeech.PrepareAsync("Auta is a brave young boy.", yo, CancellationToken.None).GetAwaiter().GetResult();
            answerSpeech.PlayAsync(prepared, _ => { }, CancellationToken.None).GetAwaiter().GetResult();

            Assert.AreEqual(true, deviceVoiceLabel);
            Assert.AreEqual(1, deviceTts.Spoken.Count);
            Assert.AreEqual("Auta is a brave young boy.", deviceTts.LastText);
            Assert.AreEqual("en-US", deviceTts.LastLocale);
        }
    }
}
