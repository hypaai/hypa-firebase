using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Offline;
using NUnit.Framework;

namespace HypaCore.Tests
{
    public class OfflineAudioStoreTests
    {
        string _tempRoot;
        long _nowMs;

        static T Run<T>(Task<T> task) => task.GetAwaiter().GetResult();
        static void Run(Task task) => task.GetAwaiter().GetResult();

        long Clock() => _nowMs;

        [SetUp]
        public void SetUp()
        {
            _nowMs = 1_700_000_000_000L;
            _tempRoot = Path.Combine(Path.GetTempPath(), "hypa-offline-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        [TearDown]
        public void TearDown()
        {
            OfflineAudioStore.Override(null);
            if (!string.IsNullOrEmpty(_tempRoot) && Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, true); } catch { /* best effort */ }
            }
        }

        IOfflineAudioStore CreateStore(bool useFileStore, long maxBytes = IOfflineAudioStore.DefaultMaxBytes)
        {
            return useFileStore
                ? (IOfflineAudioStore)new FileOfflineAudioStore(_tempRoot, maxBytes, Clock)
                : new FakeOfflineAudioStore(maxBytes, Clock);
        }

        [Test]
        public void DefaultMaxBytes_Is300MB()
        {
            Assert.AreEqual(300L * 1024 * 1024, IOfflineAudioStore.DefaultMaxBytes);
            Assert.AreEqual(300L * 1024 * 1024, CreateStore(true).MaxBytes);
            Assert.AreEqual(300L * 1024 * 1024, CreateStore(false).MaxBytes);
        }

        [Test]
        public void OfflineTextHash_ComputesLowercaseSha256Hex()
        {
            // Known SHA-256 of "hello"
            Assert.AreEqual(
                "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824",
                OfflineTextHash.Compute("hello"));
            Assert.AreEqual(
                OfflineTextHash.Compute(""),
                OfflineTextHash.Compute(null));
            Assert.AreEqual(64, OfflineTextHash.Compute("Ẹ káàrọ̀").Length);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void PutAndGet_ReturnsCachedAudio_AndUpdatesLastUsedUnixMs(bool useFileStore)
        {
            var store = CreateStore(useFileStore);
            var hash = OfflineTextHash.Compute("Hello world");
            var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };

            _nowMs = 1000;
            Run(store.PutLineAsync("story-1", "yo", "line-1", hash, "model-a", "voice-a", payload, "audio/mpeg", pinned: false, CancellationToken.None));

            _nowMs = 2500;
            var hit = Run(store.TryGetLineAsync("story-1", "yo", "line-1", hash, "model-a", "voice-a", CancellationToken.None));
            Assert.IsNotNull(hit);
            CollectionAssert.AreEqual(payload, hit.Bytes);
            Assert.AreEqual("audio/mpeg", hit.Mime);

            var manifest = Run(store.GetManifestAsync("story-1", "yo", CancellationToken.None));
            Assert.IsNotNull(manifest);
            Assert.AreEqual(2500, manifest.lines["line-1"].lastUsedUnixMs);
            Assert.AreEqual("model-a", manifest.model);
            Assert.AreEqual("voice-a", manifest.voice);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TryGetLine_TextHashMismatch_ReturnsNull(bool useFileStore)
        {
            var store = CreateStore(useFileStore);
            var hashA = OfflineTextHash.Compute("Original line");
            var hashB = OfflineTextHash.Compute("Edited line");

            Run(store.PutLineAsync("story-1", "yo", "line-1", hashA, "model-a", "voice-a", new byte[] { 9, 8, 7 }, "audio/mpeg", false, CancellationToken.None));

            var miss = Run(store.TryGetLineAsync("story-1", "yo", "line-1", hashB, "model-a", "voice-a", CancellationToken.None));
            Assert.IsNull(miss);

            var hit = Run(store.TryGetLineAsync("story-1", "yo", "line-1", hashA, "model-a", "voice-a", CancellationToken.None));
            Assert.IsNotNull(hit);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TryGetLine_VoiceOrModelMismatch_ReturnsNull_AndEmptyExpectedMatchesAny(bool useFileStore)
        {
            var store = CreateStore(useFileStore);
            var hash = OfflineTextHash.Compute("Line text");

            Run(store.PutLineAsync("story-1", "yo", "line-1", hash, "model-a", "voice-a", new byte[] { 1, 2, 3 }, "audio/mpeg", false, CancellationToken.None));

            Assert.IsNull(Run(store.TryGetLineAsync("story-1", "yo", "line-1", hash, "model-b", "voice-a", CancellationToken.None)));
            Assert.IsNull(Run(store.TryGetLineAsync("story-1", "yo", "line-1", hash, "model-a", "voice-b", CancellationToken.None)));
            Assert.IsNotNull(Run(store.TryGetLineAsync("story-1", "yo", "line-1", hash, null, null, CancellationToken.None)));
            Assert.IsNotNull(Run(store.TryGetLineAsync("story-1", "yo", "line-1", hash, "", "", CancellationToken.None)));

            // Writing a new line with a different voice invalidates prior lines from the old voice.
            var hash2 = OfflineTextHash.Compute("Line 2");
            Run(store.PutLineAsync("story-1", "yo", "line-2", hash2, "model-a", "voice-b", new byte[] { 4, 5, 6 }, "audio/mpeg", false, CancellationToken.None));

            Assert.IsNull(Run(store.TryGetLineAsync("story-1", "yo", "line-1", hash, "model-a", "voice-b", CancellationToken.None)));
            Assert.IsNotNull(Run(store.TryGetLineAsync("story-1", "yo", "line-2", hash2, "model-a", "voice-b", CancellationToken.None)));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void LruEviction_EvictsOldestLastUsedFirst_RespectingReads(bool useFileStore)
        {
            // Cap at 100 bytes; each line is 40 bytes (max 2 lines fit at once).
            var store = CreateStore(useFileStore, maxBytes: 100);
            var h1 = OfflineTextHash.Compute("l1");
            var h2 = OfflineTextHash.Compute("l2");
            var h3 = OfflineTextHash.Compute("l3");
            var data = new byte[40];

            _nowMs = 100;
            Run(store.PutLineAsync("s1", "yo", "l1", h1, "m", "v", data, "audio/mpeg", pinned: false, CancellationToken.None));

            _nowMs = 200;
            Run(store.PutLineAsync("s1", "yo", "l2", h2, "m", "v", data, "audio/mpeg", pinned: false, CancellationToken.None));

            // Touch l1 at t=300 so l2 (t=200) is now the least recently used.
            _nowMs = 300;
            Assert.IsNotNull(Run(store.TryGetLineAsync("s1", "yo", "l1", h1, "m", "v", CancellationToken.None)));

            // Adding l3 (40 bytes) brings total to 120 > 100 -> must evict l2, keeping l1 and l3.
            _nowMs = 400;
            Run(store.PutLineAsync("s2", "yo", "l3", h3, "m", "v", data, "audio/mpeg", pinned: false, CancellationToken.None));

            Assert.AreEqual(80, Run(store.TotalBytesAsync(CancellationToken.None)));
            Assert.IsNotNull(Run(store.TryGetLineAsync("s1", "yo", "l1", h1, "m", "v", CancellationToken.None)));
            Assert.IsNull(Run(store.TryGetLineAsync("s1", "yo", "l2", h2, "m", "v", CancellationToken.None)));
            Assert.IsNotNull(Run(store.TryGetLineAsync("s2", "yo", "l3", h3, "m", "v", CancellationToken.None)));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void LruEviction_PrefersNonPinnedBeforePinned_ThenEvictsOldestPinned(bool useFileStore)
        {
            var store = CreateStore(useFileStore, maxBytes: 100);
            var data = new byte[40];

            // Pinned oldest entry at t=100
            _nowMs = 100;
            Run(store.PutLineAsync("s1", "yo", "pinned-old", "h1", "m", "v", data, "audio/mpeg", pinned: true, CancellationToken.None));

            // Non-pinned newer entry at t=200
            _nowMs = 200;
            Run(store.PutLineAsync("s1", "yo", "auto-new", "h2", "m", "v", data, "audio/mpeg", pinned: false, CancellationToken.None));

            // Inserting a third 40-byte entry (total 120 > 100) should evict non-pinned "auto-new" first, preserving "pinned-old".
            _nowMs = 300;
            Run(store.PutLineAsync("s2", "yo", "pinned-new", "h3", "m", "v", data, "audio/mpeg", pinned: true, CancellationToken.None));

            Assert.AreEqual(80, Run(store.TotalBytesAsync(CancellationToken.None)));
            Assert.IsNull(Run(store.TryGetLineAsync("s1", "yo", "auto-new", "h2", "m", "v", CancellationToken.None)));
            Assert.IsNotNull(Run(store.TryGetLineAsync("s1", "yo", "pinned-old", "h1", "m", "v", CancellationToken.None)));

            // Now both remaining entries are pinned: pinned-old (lastUsed=300 from TryGet above? Let's bump clock before next put).
            // Actually TryGet above ran at t=300; let's touch pinned-new at t=400 so pinned-old (300) is oldest pinned.
            _nowMs = 400;
            Assert.IsNotNull(Run(store.TryGetLineAsync("s2", "yo", "pinned-new", "h3", "m", "v", CancellationToken.None)));

            // Adding a 4th 40-byte entry must evict oldest pinned ("pinned-old").
            _nowMs = 500;
            Run(store.PutLineAsync("s3", "yo", "pinned-newest", "h4", "m", "v", data, "audio/mpeg", pinned: true, CancellationToken.None));

            Assert.AreEqual(80, Run(store.TotalBytesAsync(CancellationToken.None)));
            Assert.IsNull(Run(store.TryGetLineAsync("s1", "yo", "pinned-old", "h1", "m", "v", CancellationToken.None)));
            Assert.IsNotNull(Run(store.TryGetLineAsync("s2", "yo", "pinned-new", "h3", "m", "v", CancellationToken.None)));
            Assert.IsNotNull(Run(store.TryGetLineAsync("s3", "yo", "pinned-newest", "h4", "m", "v", CancellationToken.None)));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ListStories_TotalBytes_DeleteStory_AndDeleteAll(bool useFileStore)
        {
            var store = CreateStore(useFileStore);

            _nowMs = 1000;
            Run(store.PutLineAsync("story-a", "yo", "l1", "h1", "m1", "v1", new byte[10], "audio/mpeg", true, CancellationToken.None));
            Run(store.PutLineAsync("story-a", "yo", "l2", "h2", "m1", "v1", new byte[25], "audio/wav", true, CancellationToken.None));

            var manifestA = Run(store.GetManifestAsync("story-a", "yo", CancellationToken.None));
            manifestA.complete = true;
            Run(store.SaveManifestAsync(manifestA, CancellationToken.None));

            _nowMs = 2000;
            Run(store.PutLineAsync("story-a", "ha", "l1", "h3", "m2", "v2", new byte[15], "audio/ogg", false, CancellationToken.None));

            Assert.AreEqual(50, Run(store.TotalBytesAsync(CancellationToken.None)));

            var stories = Run(store.ListStoriesAsync(CancellationToken.None));
            Assert.AreEqual(2, stories.Count);

            var yoSummary = stories.Single(s => s.storyId == "story-a" && s.lang == "yo");
            Assert.AreEqual(35, yoSummary.totalBytes);
            Assert.AreEqual(2, yoSummary.lineCount);
            Assert.IsTrue(yoSummary.complete);
            Assert.AreEqual("m1", yoSummary.model);
            Assert.AreEqual("v1", yoSummary.voice);

            var haSummary = stories.Single(s => s.storyId == "story-a" && s.lang == "ha");
            Assert.AreEqual(15, haSummary.totalBytes);
            Assert.AreEqual(1, haSummary.lineCount);
            Assert.IsFalse(haSummary.complete);

            // Delete only story-a/yo
            Run(store.DeleteStoryAsync("story-a", "yo", CancellationToken.None));
            Assert.AreEqual(15, Run(store.TotalBytesAsync(CancellationToken.None)));
            Assert.IsNull(Run(store.GetManifestAsync("story-a", "yo", CancellationToken.None)));
            Assert.IsNotNull(Run(store.GetManifestAsync("story-a", "ha", CancellationToken.None)));
            Assert.AreEqual(1, Run(store.ListStoriesAsync(CancellationToken.None)).Count);

            // DeleteAll
            Run(store.DeleteAllAsync(CancellationToken.None));
            Assert.AreEqual(0, Run(store.TotalBytesAsync(CancellationToken.None)));
            Assert.AreEqual(0, Run(store.ListStoriesAsync(CancellationToken.None)).Count);
        }

        [Test]
        public void FileStore_UsesExpectedOnDiskLayoutAndMimeExtensions()
        {
            var store = new FileOfflineAudioStore(_tempRoot, IOfflineAudioStore.DefaultMaxBytes, Clock);
            Run(store.PutLineAsync("s1", "yo", "line_wav", "hw", "m", "v", new byte[] { 1, 2 }, "audio/wav", false, CancellationToken.None));
            Run(store.PutLineAsync("s1", "yo", "line_ogg", "ho", "m", "v", new byte[] { 3, 4 }, "audio/ogg", false, CancellationToken.None));
            Run(store.PutLineAsync("s1", "yo", "line_mp3", "hm", "m", "v", new byte[] { 5, 6 }, "audio/mpeg", false, CancellationToken.None));

            var baseDir = Path.Combine(_tempRoot, "offline", "s1", "yo");
            Assert.IsTrue(File.Exists(Path.Combine(baseDir, "manifest.json")));
            Assert.IsTrue(File.Exists(Path.Combine(baseDir, "line_wav.wav")));
            Assert.IsTrue(File.Exists(Path.Combine(baseDir, "line_ogg.ogg")));
            Assert.IsTrue(File.Exists(Path.Combine(baseDir, "line_mp3.mp3")));
        }

        [Test]
        public void OfflineAudioStore_CurrentAndOverride()
        {
            var fake = new FakeOfflineAudioStore();
            OfflineAudioStore.Override(fake);
            Assert.AreSame(fake, OfflineAudioStore.Current);

            OfflineAudioStore.Override(null);
            Assert.IsNotNull(OfflineAudioStore.Current);
            Assert.AreNotSame(fake, OfflineAudioStore.Current);
        }
    }
}
