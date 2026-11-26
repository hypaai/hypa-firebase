using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using HypaCore;
using HypaCore.Hybrid;
using NUnit.Framework;
using UnityEngine;

namespace HypaStories.Tests
{
    public class StoryVoiceOfflineTests
    {
        sealed class FakePersistentCache : IVoicePersistentCache
        {
            public readonly List<(string storyId, string lang, string lineId, string text, string model, string voice)> Lookups = new List<(string, string, string, string, string, string)>();
            public readonly List<(string storyId, string lang, string lineId, string text, string model, string voice, byte[] bytes, string mime)> Saves = new List<(string, string, string, string, string, string, byte[], string)>();
            readonly Dictionary<string, (byte[] bytes, string mime)> _entries = new Dictionary<string, (byte[], string)>(StringComparer.Ordinal);

            static string Key(string storyId, string lang, string lineId, string text, string model, string voice)
                => $"{storyId ?? ""}|{lang ?? ""}|{lineId ?? ""}|{text ?? ""}|{model ?? ""}|{voice ?? ""}";

            public void Put(string storyId, string lang, string lineId, string text, string model, string voice, byte[] bytes, string mime = "audio/wav")
                => _entries[Key(storyId, lang, lineId, text, model, voice)] = (bytes, mime);

            public Task<(byte[] bytes, string mime)?> TryLoadAsync(string storyId, string langCode, string lineId, string text, string model, string voice, CancellationToken ct)
            {
                Lookups.Add((storyId, langCode, lineId, text, model, voice));
                if (_entries.TryGetValue(Key(storyId, langCode, lineId, text, model, voice), out var hit))
                    return Task.FromResult<(byte[] bytes, string mime)?>(hit);
                return Task.FromResult<(byte[] bytes, string mime)?>(null);
            }

            public Task SaveAsync(string storyId, string langCode, string lineId, string text, string model, string voice, byte[] bytes, string mime, CancellationToken ct)
            {
                Saves.Add((storyId, langCode, lineId, text, model, voice, bytes, mime));
                _entries[Key(storyId, langCode, lineId, text, model, voice)] = (bytes, mime);
                return Task.CompletedTask;
            }
        }

        sealed class StubHttpHandler : HttpMessageHandler
        {
            public int Calls;
            public string LastBody;
            public string Reply = "{}";
            public HttpStatusCode Status = HttpStatusCode.OK;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Calls++;
                LastBody = await request.Content.ReadAsStringAsync().ConfigureAwait(false);
                return new HttpResponseMessage(Status) { Content = new StringContent(Reply) };
            }
        }

        GameObject _host;
        StoryVoice _voice;
        StoryLanguage _yo;

        static byte[] MakeWav(int sampleCount = 1600, int sampleRate = 16000)
        {
            var samples = new float[sampleCount];
            for (var i = 0; i < sampleCount; i++) samples[i] = Mathf.Sin(i * 0.1f) * 0.2f;
            return WavEncoder.Encode16(samples, sampleCount, 1, sampleRate);
        }

        [SetUp]
        public void SetUp()
        {
            _host = new GameObject("StoryVoiceOfflineTests");
            _voice = _host.AddComponent<StoryVoice>();
            _voice.Init(_host.transform);
            _yo = StoryLanguages.Find("yo");
        }

        [TearDown]
        public void TearDown()
        {
            if (_host != null) UnityEngine.Object.DestroyImmediate(_host);
        }

        static T RunSync<T>(Task<T> task) => task.GetAwaiter().GetResult();

        [Test]
        public void CacheHit_PlaysWithoutCallingNetworkOrProxy_EvenWhenOffline()
        {
            var wav = MakeWav();
            var cache = new FakePersistentCache();
            cache.Put("tortoise", "yo", "l0", "E kaaro", "hypaai/orpheus", "Eniola", wav, "audio/wav");

            var networkCalls = 0;
            _voice.StoryId = "tortoise";
            _voice.PersistentCache = cache;
            _voice.Voices = _ => new[] { new VoiceOption { Model = "hypaai/orpheus", Voice = "Eniola" } };
            _voice.IsOffline = () => true;
            _voice.TtsHandler = (req, ct) =>
            {
                networkCalls++;
                throw new InvalidOperationException("Network should not be called on cache hit.");
            };

            var line = RunSync(_voice.PrepareAsync("E kaaro", _yo, CancellationToken.None, "l0"));

            Assert.IsNotNull(line.Clip, "Expected decoded AudioClip from persistent cache");
            Assert.Greater(line.Seconds, 0f);
            Assert.AreEqual(0, networkCalls, "Proxy must not be called on cache hit");
            Assert.AreEqual(0, cache.Saves.Count, "Cache hit should not re-save");
            Assert.AreEqual("hypaai/orpheus Eniola", _voice.LockedVoiceFor("yo")?.ToString(), "Cached voice should be locked for session");
        }

        [Test]
        public void OnlineFetch_ViaProxyClient_PersistsAudioWithRouteModelAndVoice()
        {
            var wav = MakeWav();
            var base64 = Convert.ToBase64String(wav);
            var cache = new FakePersistentCache();
            var auth = new FakeAuth();
            auth.SignInAnonymouslyAsync().GetAwaiter().GetResult();
            var stub = new StubHttpHandler
            {
                Reply = $"{{\"audioBase64\":\"{base64}\",\"mime\":\"audio/wav\",\"sampleRate\":16000,\"route\":{{\"provider\":\"hypaai\",\"model\":\"orpheus\",\"voice\":\"Eniola\"}}}}"
            };

            _voice.StoryId = "tortoise";
            _voice.PersistentCache = cache;
            _voice.ProxyClient = new HypaProxyClient("https://proxy.example", auth, stub);
            _voice.IsOffline = () => false;

            var line = RunSync(_voice.PrepareAsync("Bawo ni", _yo, CancellationToken.None, "l1"));

            Assert.IsNotNull(line.Clip, "Expected decoded AudioClip from proxy response");
            Assert.AreEqual(1, stub.Calls, "Expected one proxy /hypa/tts call");
            Assert.AreEqual(1, cache.Saves.Count, "Expected online fetch to persist audio to cache");

            var saved = cache.Saves[0];
            Assert.AreEqual("tortoise", saved.storyId);
            Assert.AreEqual("yo", saved.lang);
            Assert.AreEqual("l1", saved.lineId);
            Assert.AreEqual("Bawo ni", saved.text);
            Assert.AreEqual("hypaai/orpheus", saved.model);
            Assert.AreEqual("Eniola", saved.voice);
            Assert.AreEqual("audio/wav", saved.mime);
            CollectionAssert.AreEqual(wav, saved.bytes);
            Assert.AreEqual("hypaai/orpheus Eniola", _voice.LockedVoiceFor("yo")?.ToString());
        }

        [Test]
        public void OnlineFetch_SignedAudioUrl_DownloadsImmediatelyAndPersistsBytes()
        {
            var wav = MakeWav();
            var cache = new FakePersistentCache();
            string downloadedUrl = null;

            _voice.StoryId = "tortoise";
            _voice.PersistentCache = cache;
            _voice.IsOffline = () => false;
            _voice.TtsHandler = (req, ct) => Task.FromResult(new TtsResponse
            {
                audioUrl = "https://signed.example/audio/123.wav",
                mime = "audio/wav",
                sampleRate = 16000,
                route = new ProxyRoute { provider = "hypaai", model = "hypaai/orpheus", voice = "Eniola" }
            });
            _voice.DownloadAudioBytes = (url, ct) =>
            {
                downloadedUrl = url;
                return Task.FromResult(wav);
            };

            var line = RunSync(_voice.PrepareAsync("Omi tutu", _yo, CancellationToken.None, "l2"));

            Assert.IsNotNull(line.Clip);
            Assert.AreEqual("https://signed.example/audio/123.wav", downloadedUrl);
            Assert.AreEqual(1, cache.Saves.Count);
            CollectionAssert.AreEqual(wav, cache.Saves[0].bytes);
            Assert.AreEqual("hypaai/orpheus", cache.Saves[0].model);
            Assert.AreEqual("Eniola", cache.Saves[0].voice);
        }

        [Test]
        public void OfflineAndCacheMiss_ImmediatelyFallsBackToSilent_WithoutRetryingOrStalling()
        {
            var cache = new FakePersistentCache();
            var networkCalls = 0;

            _voice.StoryId = "tortoise";
            _voice.PersistentCache = cache;
            _voice.IsOffline = () => true;
            _voice.TtsHandler = (req, ct) =>
            {
                networkCalls++;
                return Task.FromResult(new TtsResponse());
            };

            var sw = Stopwatch.StartNew();
            var line = RunSync(_voice.PrepareAsync("Uncached offline line", _yo, CancellationToken.None, "l99"));
            sw.Stop();

            Assert.IsNull(line.Clip, "Expected silent line on offline cache miss");
            Assert.AreEqual("Uncached offline line", line.Text);
            Assert.AreEqual(StoryVoice.Silent("Uncached offline line").Seconds, line.Seconds, 0.001f);
            Assert.AreEqual(0, networkCalls, "Offline cache miss must skip network calls and retries");
            Assert.Less(sw.ElapsedMilliseconds, 500, "Offline fallback must return immediately without stalling");
        }

        [Test]
        public void VoiceMismatch_TreatedAsCacheMiss_AndRefetchesWhenOnline()
        {
            var wavA = MakeWav(1600);
            var wavB = MakeWav(3200);
            var cache = new FakePersistentCache();
            cache.Put("tortoise", "yo", "l0", "E kaaro", "hypaai/orpheus", "VoiceA", wavA, "audio/wav");

            var requestedVoices = new List<string>();
            _voice.StoryId = "tortoise";
            _voice.PersistentCache = cache;
            _voice.IsOffline = () => false;
            _voice.Voices = _ => new[] { new VoiceOption { Model = "hypaai/orpheus", Voice = "VoiceA" } };
            _voice.TtsHandler = (req, ct) =>
            {
                requestedVoices.Add(req.voice);
                return Task.FromResult(new TtsResponse
                {
                    audioBase64 = Convert.ToBase64String(wavB),
                    mime = "audio/wav",
                    sampleRate = 16000,
                    route = new ProxyRoute { provider = "hypaai", model = "orpheus", voice = req.voice }
                });
            };

            // First call matches cached VoiceA -> cache hit, no network call.
            var first = RunSync(_voice.PrepareAsync("E kaaro", _yo, CancellationToken.None, "l0"));
            Assert.IsNotNull(first.Clip);
            Assert.AreEqual(0, requestedVoices.Count);

            // Switch to VoiceB -> mismatch with cached VoiceA -> refetches online and saves VoiceB.
            _voice.Voices = _ => new[] { new VoiceOption { Model = "hypaai/orpheus", Voice = "VoiceB" } };
            var second = RunSync(_voice.PrepareAsync("E kaaro", _yo, CancellationToken.None, "l0"));

            Assert.IsNotNull(second.Clip);
            CollectionAssert.AreEqual(new[] { "VoiceB" }, requestedVoices, "Voice change must trigger online refetch");
            Assert.AreEqual(1, cache.Saves.Count);
            Assert.AreEqual("VoiceB", cache.Saves[0].voice);
            Assert.AreEqual("hypaai/orpheus VoiceB", _voice.LockedVoiceFor("yo")?.ToString());
        }

        [Test]
        public void StoryPlayer_PassesStoryIdAndCaptionIdToPersistentCache()
        {
            var wav = MakeWav();
            var cache = new FakePersistentCache();
            cache.Put("story-42", "en", "cap-0", "Opening line", "hypaai/orpheus", "Ada", wav, "audio/wav");

            _voice.PersistentCache = cache;
            _voice.IsOffline = () => true;

            var story = new StoryInfo
            {
                Id = "story-42",
                Voices = new[] { new VoiceOption { Model = "hypaai/orpheus", Voice = "Ada" } },
                Timeline = new StoryTimeline
                {
                    Duration = 5f,
                    Captions = new[] { new Caption { Id = "cap-0", At = 0f, Until = 5f, Text = "Opening line" } }
                }
            };

            var player = new StoryPlayer(_voice);
            player.Load(story, StoryLanguages.Find("en"));
            player.PrepareAsync(CancellationToken.None).GetAwaiter().GetResult();

            Assert.AreEqual("story-42", _voice.StoryId);
            Assert.IsTrue(cache.Lookups.Exists(l => l.storyId == "story-42" && l.lang == "en" && l.lineId == "cap-0" && l.text == "Opening line" && l.voice == "Ada"));
        }
    }
}
