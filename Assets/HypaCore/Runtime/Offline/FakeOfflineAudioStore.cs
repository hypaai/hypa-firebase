using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HypaCore.Offline
{
    /// <summary>
    /// In-memory <see cref="IOfflineAudioStore"/> for Editor previews and unit tests.
    /// Implements the exact same hash/voice/model checks and LRU eviction rules as <see cref="FileOfflineAudioStore"/>.
    /// </summary>
    public sealed class FakeOfflineAudioStore : IOfflineAudioStore
    {
        sealed class StoryBucket
        {
            public OfflineManifest Manifest;
            public readonly Dictionary<string, byte[]> AudioByLineId = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        }

        readonly object _lock = new object();
        readonly Dictionary<string, StoryBucket> _buckets = new Dictionary<string, StoryBucket>(StringComparer.Ordinal);
        readonly Func<long> _utcNowUnixMs;

        public long MaxBytes { get; }

        public FakeOfflineAudioStore(
            long maxBytes = IOfflineAudioStore.DefaultMaxBytes,
            Func<long> utcNowUnixMs = null)
        {
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes), "MaxBytes must be positive.");
            MaxBytes = maxBytes;
            _utcNowUnixMs = utcNowUnixMs ?? OfflineAudioHelpers.DefaultUtcNowUnixMs;
        }

        public Task<OfflineAudioData> TryGetLineAsync(
            string storyId,
            string lang,
            string lineId,
            string expectedTextHash,
            string expectedModel,
            string expectedVoice,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(storyId) || string.IsNullOrWhiteSpace(lang) || string.IsNullOrWhiteSpace(lineId))
                return Task.FromResult<OfflineAudioData>(null);

            lock (_lock)
            {
                if (!_buckets.TryGetValue(BucketKey(storyId, lang), out var bucket)) return Task.FromResult<OfflineAudioData>(null);
                if (OfflineAudioHelpers.ModelOrVoiceMismatch(bucket.Manifest, expectedModel, expectedVoice))
                    return Task.FromResult<OfflineAudioData>(null);
                if (!bucket.Manifest.lines.TryGetValue(lineId, out var entry) || entry == null)
                    return Task.FromResult<OfflineAudioData>(null);
                if (!string.IsNullOrEmpty(expectedTextHash) &&
                    !string.Equals(entry.textHash, expectedTextHash, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<OfflineAudioData>(null);
                if (!bucket.AudioByLineId.TryGetValue(lineId, out var audio) || audio == null)
                    return Task.FromResult<OfflineAudioData>(null);

                entry.lastUsedUnixMs = _utcNowUnixMs();
                var copy = new byte[audio.Length];
                Buffer.BlockCopy(audio, 0, copy, 0, audio.Length);
                return Task.FromResult(new OfflineAudioData(copy, entry.mime));
            }
        }

        public Task PutLineAsync(
            string storyId,
            string lang,
            string lineId,
            string textHash,
            string model,
            string voice,
            byte[] bytes,
            string mime,
            bool pinned,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            var safeLineId = OfflineAudioHelpers.SanitizeSegment(lineId, nameof(lineId));
            var normalizedMime = OfflineAudioHelpers.NormalizeMime(mime);
            var ext = OfflineAudioHelpers.ExtensionForMime(normalizedMime);
            var fileName = safeLineId + "." + ext;

            lock (_lock)
            {
                var key = BucketKey(storyId, lang);
                if (!_buckets.TryGetValue(key, out var bucket))
                {
                    bucket = new StoryBucket
                    {
                        Manifest = new OfflineManifest
                        {
                            storyId = storyId,
                            lang = lang,
                            lines = new Dictionary<string, OfflineLineEntry>(StringComparer.Ordinal)
                        }
                    };
                    _buckets[key] = bucket;
                }

                if (OfflineAudioHelpers.ShouldInvalidateForVoiceOrModelChange(bucket.Manifest, model, voice))
                {
                    bucket.Manifest.lines.Clear();
                    bucket.AudioByLineId.Clear();
                    bucket.Manifest.complete = false;
                }

                var now = _utcNowUnixMs();
                if (!string.IsNullOrEmpty(model)) bucket.Manifest.model = model;
                if (!string.IsNullOrEmpty(voice)) bucket.Manifest.voice = voice;
                bucket.Manifest.updatedAtUnixMs = now;

                var copy = new byte[bytes.Length];
                Buffer.BlockCopy(bytes, 0, copy, 0, bytes.Length);
                bucket.AudioByLineId[lineId] = copy;

                bucket.Manifest.lines[lineId] = new OfflineLineEntry
                {
                    lineId = lineId,
                    fileName = fileName,
                    mime = normalizedMime,
                    textHash = textHash,
                    bytes = copy.Length,
                    lastUsedUnixMs = now,
                    pinned = pinned
                };

                EnforceMaxBytesLocked(key, lineId);
            }

            return Task.CompletedTask;
        }

        public Task<OfflineManifest> GetManifestAsync(string storyId, string lang, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(storyId) || string.IsNullOrWhiteSpace(lang))
                return Task.FromResult<OfflineManifest>(null);

            lock (_lock)
            {
                if (!_buckets.TryGetValue(BucketKey(storyId, lang), out var bucket))
                    return Task.FromResult<OfflineManifest>(null);
                return Task.FromResult(CloneManifest(bucket.Manifest));
            }
        }

        public Task SaveManifestAsync(OfflineManifest manifest, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));

            lock (_lock)
            {
                var key = BucketKey(manifest.storyId, manifest.lang);
                if (!_buckets.TryGetValue(key, out var bucket))
                {
                    bucket = new StoryBucket();
                    _buckets[key] = bucket;
                }
                bucket.Manifest = CloneManifest(manifest);
                if (bucket.Manifest.updatedAtUnixMs <= 0)
                    bucket.Manifest.updatedAtUnixMs = _utcNowUnixMs();
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OfflineStorySummary>> ListStoriesAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var list = new List<OfflineStorySummary>(_buckets.Count);
                foreach (var bucket in _buckets.Values)
                {
                    list.Add(OfflineAudioHelpers.ToSummary(bucket.Manifest));
                }
                return Task.FromResult<IReadOnlyList<OfflineStorySummary>>(list);
            }
        }

        public Task<long> TotalBytesAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_lock)
            {
                long total = 0;
                foreach (var bucket in _buckets.Values)
                {
                    foreach (var entry in bucket.Manifest.lines.Values)
                    {
                        if (entry != null) total += Math.Max(0, entry.bytes);
                    }
                }
                return Task.FromResult(total);
            }
        }

        public Task DeleteStoryAsync(string storyId, string lang, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(storyId) || string.IsNullOrWhiteSpace(lang)) return Task.CompletedTask;

            lock (_lock)
            {
                _buckets.Remove(BucketKey(storyId, lang));
            }
            return Task.CompletedTask;
        }

        public Task DeleteAllAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_lock)
            {
                _buckets.Clear();
            }
            return Task.CompletedTask;
        }

        static string BucketKey(string storyId, string lang)
        {
            var s = OfflineAudioHelpers.SanitizeSegment(storyId, nameof(storyId));
            var l = OfflineAudioHelpers.SanitizeSegment(lang, nameof(lang));
            return s + "\0" + l;
        }

        static OfflineManifest CloneManifest(OfflineManifest source)
        {
            var copy = new OfflineManifest
            {
                storyId = source.storyId,
                lang = source.lang,
                model = source.model,
                voice = source.voice,
                updatedAtUnixMs = source.updatedAtUnixMs,
                complete = source.complete,
                lines = new Dictionary<string, OfflineLineEntry>(StringComparer.Ordinal)
            };
            if (source.lines != null)
            {
                foreach (var kv in source.lines)
                {
                    if (kv.Value == null) continue;
                    copy.lines[kv.Key] = new OfflineLineEntry
                    {
                        lineId = kv.Value.lineId,
                        fileName = kv.Value.fileName,
                        mime = kv.Value.mime,
                        textHash = kv.Value.textHash,
                        bytes = kv.Value.bytes,
                        lastUsedUnixMs = kv.Value.lastUsedUnixMs,
                        pinned = kv.Value.pinned
                    };
                }
            }
            return copy;
        }

        sealed class Candidate
        {
            public string BucketKey;
            public StoryBucket Bucket;
            public string LineId;
            public OfflineLineEntry Entry;
            public bool IsJustWritten;
        }

        void EnforceMaxBytesLocked(string protectedBucketKey, string protectedLineId)
        {
            long total = 0;
            var candidates = new List<Candidate>();

            foreach (var bkv in _buckets)
            {
                var bucket = bkv.Value;
                foreach (var lkv in bucket.Manifest.lines)
                {
                    var entry = lkv.Value;
                    if (entry == null) continue;
                    total += Math.Max(0, entry.bytes);
                    candidates.Add(new Candidate
                    {
                        BucketKey = bkv.Key,
                        Bucket = bucket,
                        LineId = lkv.Key,
                        Entry = entry,
                        IsJustWritten = string.Equals(bkv.Key, protectedBucketKey, StringComparison.Ordinal) &&
                                        string.Equals(lkv.Key, protectedLineId, StringComparison.Ordinal)
                    });
                }
            }

            if (total <= MaxBytes) return;

            candidates.Sort((a, b) =>
            {
                var cmp = a.IsJustWritten.CompareTo(b.IsJustWritten);
                if (cmp != 0) return cmp;
                cmp = a.Entry.pinned.CompareTo(b.Entry.pinned);
                if (cmp != 0) return cmp;
                cmp = a.Entry.lastUsedUnixMs.CompareTo(b.Entry.lastUsedUnixMs);
                if (cmp != 0) return cmp;
                cmp = string.CompareOrdinal(a.Bucket.Manifest.storyId, b.Bucket.Manifest.storyId);
                if (cmp != 0) return cmp;
                cmp = string.CompareOrdinal(a.Bucket.Manifest.lang, b.Bucket.Manifest.lang);
                if (cmp != 0) return cmp;
                return string.CompareOrdinal(a.LineId, b.LineId);
            });

            var now = _utcNowUnixMs();
            var emptyBuckets = new List<string>();
            for (var i = 0; i < candidates.Count && total > MaxBytes; i++)
            {
                var c = candidates[i];
                c.Bucket.Manifest.lines.Remove(c.LineId);
                c.Bucket.AudioByLineId.Remove(c.LineId);
                c.Bucket.Manifest.complete = false;
                c.Bucket.Manifest.updatedAtUnixMs = now;
                total -= Math.Max(0, c.Entry.bytes);
                if (c.Bucket.Manifest.lines.Count == 0)
                {
                    emptyBuckets.Add(c.BucketKey);
                }
            }

            for (var i = 0; i < emptyBuckets.Count; i++)
            {
                _buckets.Remove(emptyBuckets[i]);
            }
        }
    }
}
