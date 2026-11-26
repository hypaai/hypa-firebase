using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Hybrid;
using NUnit.Framework;

namespace HypaStories.Tests
{
    public class StoryOfflineDownloaderTests
    {
        sealed class FakeOfflineSink : IOfflineLineSink
        {
            public sealed class SavedLine
            {
                public string StoryId, Lang, LineId, TextHash, Model, Voice, Mime;
                public byte[] AudioBytes;
            }

            public readonly List<SavedLine> Saved = new List<SavedLine>();
            public readonly Dictionary<string, (bool complete, string model, string voice, int count)> Manifests
                = new Dictionary<string, (bool, string, string, int)>();

            static string ManifestKey(string storyId, string lang) => storyId + "|" + lang;

            public void SeedLine(string storyId, string lang, string lineId, string text, string model, string voice, byte[] bytes, string mime = "audio/mpeg")
            {
                Saved.Add(new SavedLine
                {
                    StoryId = storyId,
                    Lang = lang,
                    LineId = lineId,
                    TextHash = StoryOfflineDownloader.HashText(text),
                    Model = model,
                    Voice = voice,
                    AudioBytes = bytes,
                    Mime = mime,
                });
            }

            public void SeedManifest(string storyId, string lang, bool complete, string model, string voice, int lineCount = 0)
            {
                Manifests[ManifestKey(storyId, lang)] = (complete, model, voice, lineCount);
            }

            public Task<bool> HasLineAsync(string storyId, string lang, string lineId, string textHash, string model, string voice, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                var found = Saved.Any(s =>
                    s.StoryId == storyId && s.Lang == lang && s.LineId == lineId
                    && s.TextHash == textHash && s.Model == model && s.Voice == voice);
                return Task.FromResult(found);
            }

            public Task SaveLineAsync(string storyId, string lang, string lineId, string textHash, string model, string voice, byte[] audioBytes, string mime, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                Saved.RemoveAll(s => s.StoryId == storyId && s.Lang == lang && s.LineId == lineId && s.Model == model && s.Voice == voice);
                Saved.Add(new SavedLine
                {
                    StoryId = storyId,
                    Lang = lang,
                    LineId = lineId,
                    TextHash = textHash,
                    Model = model,
                    Voice = voice,
                    AudioBytes = audioBytes,
                    Mime = mime,
                });
                return Task.CompletedTask;
            }

            public Task MarkCompleteAsync(string storyId, string lang, string model, string voice, int lineCount, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                Manifests[ManifestKey(storyId, lang)] = (true, model, voice, lineCount);
                return Task.CompletedTask;
            }

            public Task<(bool complete, string model, string voice)> GetStatusAsync(string storyId, string lang, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                if (Manifests.TryGetValue(ManifestKey(storyId, lang), out var m))
                    return Task.FromResult((m.complete, m.model, m.voice));
                return Task.FromResult((false, (string)null, (string)null));
            }
        }

        sealed class FakeOfflineTts : IOfflineTtsClient
        {
            public readonly List<TtsRequest> Requests = new List<TtsRequest>();
            public readonly List<string> DownloadedUrls = new List<string>();
            public Func<TtsRequest, CancellationToken, Task<TtsResponse>> OnTts;
            public Func<string, CancellationToken, Task<byte[]>> OnDownload;

            public Task<TtsResponse> TtsAsync(TtsRequest request, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                Requests.Add(request);
                return OnTts(request, ct);
            }

            public Task<byte[]> DownloadAudioAsync(string audioUrl, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                DownloadedUrls.Add(audioUrl);
                return OnDownload != null
                    ? OnDownload(audioUrl, ct)
                    : Task.FromResult(Encoding.UTF8.GetBytes("url-audio:" + audioUrl));
            }
        }

        static StoryInfo MakeStory(string id = "test-story", VoiceOption[] voices = null)
        {
            return new StoryInfo
            {
                Id = id,
                Title = "Test Story",
                Voices = voices ?? Array.Empty<VoiceOption>(),
                Timeline = new StoryTimeline
                {
                    Captions = new[]
                    {
                        new Caption { Id = "c1", Text = "Line one.", Tr = new Dictionary<string, string> { ["yo"] = "Ìlà kínní." } },
                        new Caption { Id = "c2", Text = "Line two.", Tr = new Dictionary<string, string> { ["yo"] = "Ìlà kejì." } },
                        new Caption { Id = "c3", Text = "Line three.", Tr = new Dictionary<string, string> { ["yo"] = "Ìlà kẹta." } },
                    }
                }
            };
        }

        static void Inline(Func<Task> body)
        {
            var prev = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try { body().GetAwaiter().GetResult(); }
            finally { SynchronizationContext.SetSynchronizationContext(prev); }
        }

        [Test]
        public void Download_FullStory_ReportsProgressZeroToOne_AndSavesAllLines() => Inline(async () =>
        {
            var sink = new FakeOfflineSink();
            var tts = new FakeOfflineTts
            {
                OnTts = (req, ct) => Task.FromResult(new TtsResponse
                {
                    audioBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("audio:" + req.text)),
                    mime = "audio/mpeg",
                    route = new ProxyRoute { provider = "hypaai", model = "orpheus", voice = "Toyin" },
                })
            };
            var downloader = new StoryOfflineDownloader(sink, tts) { PreferInline = true };
            var story = MakeStory();
            var yo = StoryLanguages.Find("yo");

            var states = new List<OfflineDownloadState>();
            downloader.StateChanged += (sid, lang, st) =>
            {
                Assert.AreEqual(story.Id, sid);
                Assert.AreEqual("yo", lang);
                states.Add(st);
            };

            var finalState = await downloader.DownloadAsync(story, yo);

            Assert.AreEqual(OfflineDownloadStatus.Downloaded, finalState.Status);
            Assert.AreEqual(1f, finalState.Progress, 1e-5f);
            Assert.AreEqual(3, finalState.CompletedLines);
            Assert.AreEqual(3, finalState.TotalLines);
            Assert.AreEqual(OfflineDownloadStatus.Downloaded, downloader.GetState(story.Id, "yo").Status);

            // Progress goes 0 -> 1/3 -> 2/3 -> 1, then Downloaded(1)
            Assert.AreEqual(5, states.Count);
            Assert.AreEqual(OfflineDownloadStatus.Downloading, states[0].Status);
            Assert.AreEqual(0f, states[0].Progress, 1e-5f);
            Assert.AreEqual(1f / 3f, states[1].Progress, 1e-5f);
            Assert.AreEqual(2f / 3f, states[2].Progress, 1e-5f);
            Assert.AreEqual(1f, states[3].Progress, 1e-5f);
            Assert.AreEqual(OfflineDownloadStatus.Downloaded, states[4].Status);

            Assert.AreEqual(3, sink.Saved.Count);
            Assert.AreEqual("Ìlà kínní.", tts.Requests[0].text);
            Assert.AreEqual("Ìlà kejì.", tts.Requests[1].text);
            Assert.AreEqual("Ìlà kẹta.", tts.Requests[2].text);
            Assert.IsTrue(sink.Manifests.TryGetValue(story.Id + "|yo", out var manifest));
            Assert.IsTrue(manifest.complete);
            Assert.AreEqual("hypaai/orpheus", manifest.model);
            Assert.AreEqual("Toyin", manifest.voice);
            Assert.AreEqual(3, manifest.count);
        });

        [Test]
        public void Download_InlineBase64_DecodesDirectlyWithoutDownloadingUrl() => Inline(async () =>
        {
            var expected = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            var sink = new FakeOfflineSink();
            var tts = new FakeOfflineTts
            {
                OnTts = (req, ct) => Task.FromResult(new TtsResponse
                {
                    audioBase64 = Convert.ToBase64String(expected),
                    mime = "audio/wav",
                    route = new ProxyRoute { provider = "openai", model = "gpt-4o-mini-tts", voice = "fable" },
                })
            };
            var downloader = new StoryOfflineDownloader(sink, tts) { PreferInline = true };
            var story = MakeStory();
            var en = StoryLanguages.Find("en");

            await downloader.DownloadAsync(story, en);

            Assert.IsTrue(tts.Requests.All(r => r.inline == true));
            Assert.IsEmpty(tts.DownloadedUrls);
            Assert.AreEqual(3, sink.Saved.Count);
            foreach (var line in sink.Saved)
            {
                CollectionAssert.AreEqual(expected, line.AudioBytes);
                Assert.AreEqual("audio/wav", line.Mime);
            }
        });

        [Test]
        public void Download_AudioUrl_DownloadsBytesImmediately() => Inline(async () =>
        {
            var sink = new FakeOfflineSink();
            var counter = 0;
            var tts = new FakeOfflineTts
            {
                OnTts = (req, ct) => Task.FromResult(new TtsResponse
                {
                    audioUrl = $"https://signed.example/audio-{++counter}.mp3",
                    mime = "audio/mpeg",
                    route = new ProxyRoute { provider = "hypaai", model = "orpheus", voice = "Eniola" },
                }),
                OnDownload = (url, ct) => Task.FromResult(Encoding.UTF8.GetBytes("bytes-for-" + url)),
            };
            var downloader = new StoryOfflineDownloader(sink, tts) { PreferInline = false };
            var story = MakeStory();
            var en = StoryLanguages.Find("en");

            await downloader.DownloadAsync(story, en);

            Assert.IsTrue(tts.Requests.All(r => r.inline == null));
            CollectionAssert.AreEqual(
                new[] { "https://signed.example/audio-1.mp3", "https://signed.example/audio-2.mp3", "https://signed.example/audio-3.mp3" },
                tts.DownloadedUrls);
            Assert.AreEqual("bytes-for-https://signed.example/audio-1.mp3", Encoding.UTF8.GetString(sink.Saved[0].AudioBytes));
        });

        [Test]
        public void Download_VoiceLock_FirstLineLocksVoice_AndSubsequentLinesRequestIt() => Inline(async () =>
        {
            var sink = new FakeOfflineSink();
            var tts = new FakeOfflineTts
            {
                OnTts = (req, ct) => Task.FromResult(new TtsResponse
                {
                    audioBase64 = Convert.ToBase64String(new byte[] { 9, 9 }),
                    mime = "audio/mpeg",
                    route = new ProxyRoute { provider = "hypaai", model = "orpheus", voice = "Toyin" },
                })
            };
            var downloader = new StoryOfflineDownloader(sink, tts);
            var story = MakeStory();
            var yo = StoryLanguages.Find("yo");

            await downloader.DownloadAsync(story, yo);

            Assert.AreEqual(3, tts.Requests.Count);
            Assert.IsNull(tts.Requests[0].model, "first line asks Auto when story has no configured voice");
            Assert.IsNull(tts.Requests[0].voice);
            Assert.AreEqual("hypaai/orpheus", tts.Requests[1].model);
            Assert.AreEqual("Toyin", tts.Requests[1].voice);
            Assert.AreEqual("hypaai/orpheus", tts.Requests[2].model);
            Assert.AreEqual("Toyin", tts.Requests[2].voice);
        });

        [Test]
        public void Download_WhenLockedVoiceChangesFromPreviousManifest_RedownloadsAllLines() => Inline(async () =>
        {
            var sink = new FakeOfflineSink();
            var story = MakeStory();
            var yo = StoryLanguages.Find("yo");

            // Previous partial manifest had c1 and c2 cached under OldVoice, c3 missing.
            sink.SeedManifest(story.Id, "yo", complete: false, model: "hypaai/orpheus", voice: "OldVoice");
            sink.SeedLine(story.Id, "yo", "c1", "Ìlà kínní.", "hypaai/orpheus", "OldVoice", new byte[] { 1 });
            sink.SeedLine(story.Id, "yo", "c2", "Ìlà kejì.", "hypaai/orpheus", "OldVoice", new byte[] { 2 });

            var tts = new FakeOfflineTts
            {
                OnTts = (req, ct) => Task.FromResult(new TtsResponse
                {
                    audioBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("new:" + req.text)),
                    mime = "audio/mpeg",
                    // Server routes to NewVoice instead of OldVoice
                    route = new ProxyRoute { provider = "hypaai", model = "orpheus", voice = "NewVoice" },
                })
            };
            var downloader = new StoryOfflineDownloader(sink, tts);

            var state = await downloader.DownloadAsync(story, yo);

            Assert.AreEqual(OfflineDownloadStatus.Downloaded, state.Status);
            // c3 triggered the voice change -> c1 and c2 were re-downloaded under NewVoice
            var newVoiceLines = sink.Saved.Where(s => s.Model == "hypaai/orpheus" && s.Voice == "NewVoice").ToList();
            Assert.AreEqual(3, newVoiceLines.Count);
            CollectionAssert.AreEquivalent(new[] { "c1", "c2", "c3" }, newVoiceLines.Select(s => s.LineId));
            Assert.AreEqual("NewVoice", sink.Manifests[story.Id + "|yo"].voice);
        });

        [Test]
        public void Download_PreventsDuplicateConcurrentDownloadsForSameStoryAndLang() => Inline(async () =>
        {
            var sink = new FakeOfflineSink();
            var gate = new TaskCompletionSource<TtsResponse>();
            var calls = 0;
            var tts = new FakeOfflineTts
            {
                OnTts = (req, ct) =>
                {
                    if (Interlocked.Increment(ref calls) == 1) return gate.Task;
                    return Task.FromResult(new TtsResponse
                    {
                        audioBase64 = Convert.ToBase64String(new byte[] { 4, 2 }),
                        mime = "audio/mpeg",
                        route = new ProxyRoute { provider = "hypaai", model = "orpheus", voice = "Toyin" },
                    });
                }
            };
            var downloader = new StoryOfflineDownloader(sink, tts);
            var story = MakeStory();
            var yo = StoryLanguages.Find("yo");

            var t1 = downloader.DownloadAsync(story, yo);
            var t2 = downloader.DownloadAsync(story, yo);
            Assert.AreSame(t1, t2, "concurrent call for the same (storyId, lang) returns the existing task");
            Assert.AreEqual(1, calls);

            gate.SetResult(new TtsResponse
            {
                audioBase64 = Convert.ToBase64String(new byte[] { 4, 2 }),
                mime = "audio/mpeg",
                route = new ProxyRoute { provider = "hypaai", model = "orpheus", voice = "Toyin" },
            });

            var result = await t1;
            Assert.AreEqual(OfflineDownloadStatus.Downloaded, result.Status);
            Assert.AreEqual(3, calls);
        });

        [Test]
        public void Download_Cancellation_StopsAndResetsStateWithoutMarkingComplete() => Inline(async () =>
        {
            var sink = new FakeOfflineSink();
            var secondStarted = new TaskCompletionSource<bool>();
            var secondGate = new TaskCompletionSource<TtsResponse>();
            var calls = 0;
            var tts = new FakeOfflineTts
            {
                OnTts = async (req, ct) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        return new TtsResponse
                        {
                            audioBase64 = Convert.ToBase64String(new byte[] { 1 }),
                            mime = "audio/mpeg",
                            route = new ProxyRoute { provider = "hypaai", model = "orpheus", voice = "Toyin" },
                        };
                    }
                    secondStarted.TrySetResult(true);
                    using (ct.Register(() => secondGate.TrySetCanceled(ct)))
                        return await secondGate.Task;
                }
            };
            var downloader = new StoryOfflineDownloader(sink, tts);
            var story = MakeStory();
            var yo = StoryLanguages.Find("yo");

            var task = downloader.DownloadAsync(story, yo);
            await secondStarted.Task;
            downloader.Cancel(story.Id, yo.Code);

            Assert.ThrowsAsync<TaskCanceledException>(async () => await task);
            Assert.AreEqual(OfflineDownloadStatus.NotDownloaded, downloader.GetState(story.Id, yo.Code).Status);
            Assert.IsFalse(sink.Manifests.ContainsKey(story.Id + "|yo"));
        });

        [Test]
        public void RefreshStatus_ReflectsStoragePerLanguage() => Inline(async () =>
        {
            var sink = new FakeOfflineSink();
            sink.SeedManifest("s1", "yo", complete: true, model: "hypaai/orpheus", voice: "Toyin", lineCount: 3);
            var downloader = new StoryOfflineDownloader(sink, new FakeOfflineTts());

            var yoState = await downloader.RefreshStatusAsync("s1", "yo");
            var frState = await downloader.RefreshStatusAsync("s1", "fr");

            Assert.AreEqual(OfflineDownloadStatus.Downloaded, yoState.Status);
            Assert.AreEqual(OfflineDownloadStatus.NotDownloaded, frState.Status);
            Assert.AreEqual(OfflineDownloadStatus.Downloaded, downloader.GetState("s1", "yo").Status);
            Assert.AreEqual(OfflineDownloadStatus.NotDownloaded, downloader.GetState("s1", "fr").Status);
        });
    }
}
