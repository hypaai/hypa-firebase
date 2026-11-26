using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;

namespace HypaCore.Offline
{
    /// <summary>
    /// Native and Editor implementation storing audio under
    /// <c>{root}/offline/{storyId}/{lang}/{lineId}.{ext}</c> and <c>{root}/offline/{storyId}/{lang}/manifest.json</c>.
    /// </summary>
    public sealed class FileOfflineAudioStore : IOfflineAudioStore
    {
        const string OfflineFolderName = "offline";
        const string ManifestFileName = "manifest.json";

        static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Include
        };

        readonly string _offlineRoot;
        readonly Func<long> _utcNowUnixMs;
        readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        public long MaxBytes { get; }

        public FileOfflineAudioStore(
            string rootPath = null,
            long maxBytes = IOfflineAudioStore.DefaultMaxBytes,
            Func<long> utcNowUnixMs = null)
        {
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes), "MaxBytes must be positive.");
            var baseRoot = string.IsNullOrWhiteSpace(rootPath) ? Application.persistentDataPath : rootPath;
            _offlineRoot = Path.Combine(baseRoot, OfflineFolderName);
            MaxBytes = maxBytes;
            _utcNowUnixMs = utcNowUnixMs ?? OfflineAudioHelpers.DefaultUtcNowUnixMs;
        }

        public async Task<OfflineAudioData> TryGetLineAsync(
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
                return null;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var dir = GetStoryLangDirectory(storyId, lang);
                var manifest = ReadManifestUnsafe(dir);
                if (manifest == null || manifest.lines == null) return null;
                if (OfflineAudioHelpers.ModelOrVoiceMismatch(manifest, expectedModel, expectedVoice)) return null;
                if (!manifest.lines.TryGetValue(lineId, out var entry) || entry == null) return null;
                if (!string.IsNullOrEmpty(expectedTextHash) &&
                    !string.Equals(entry.textHash, expectedTextHash, StringComparison.OrdinalIgnoreCase))
                    return null;

                if (string.IsNullOrEmpty(entry.fileName)) return null;
                var audioPath = Path.Combine(dir, entry.fileName);
                if (!File.Exists(audioPath))
                {
                    manifest.lines.Remove(lineId);
                    manifest.complete = false;
                    manifest.updatedAtUnixMs = _utcNowUnixMs();
                    WriteManifestOrCleanupUnsafe(dir, manifest);
                    return null;
                }

                var bytes = File.ReadAllBytes(audioPath);
                entry.bytes = bytes.Length;
                entry.lastUsedUnixMs = _utcNowUnixMs();
                WriteManifestAtomicUnsafe(dir, manifest);
                return new OfflineAudioData(bytes, entry.mime);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task PutLineAsync(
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

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var dir = GetStoryLangDirectory(storyId, lang);
                Directory.CreateDirectory(dir);

                var now = _utcNowUnixMs();
                var manifest = ReadManifestUnsafe(dir) ?? new OfflineManifest
                {
                    storyId = storyId,
                    lang = lang,
                    lines = new Dictionary<string, OfflineLineEntry>(StringComparer.Ordinal)
                };
                if (manifest.lines == null)
                    manifest.lines = new Dictionary<string, OfflineLineEntry>(StringComparer.Ordinal);

                // If the locked model or voice changed for this (storyId, lang), invalidate stale lines.
                if (OfflineAudioHelpers.ShouldInvalidateForVoiceOrModelChange(manifest, model, voice))
                {
                    foreach (var oldEntry in manifest.lines.Values)
                    {
                        DeleteFileQuietly(oldEntry != null ? Path.Combine(dir, oldEntry.fileName ?? string.Empty) : null);
                    }
                    manifest.lines.Clear();
                    manifest.complete = false;
                }

                // If replacing an existing line with a different extension, remove the old file.
                if (manifest.lines.TryGetValue(lineId, out var existing) && existing != null &&
                    !string.IsNullOrEmpty(existing.fileName) &&
                    !string.Equals(existing.fileName, fileName, StringComparison.Ordinal))
                {
                    DeleteFileQuietly(Path.Combine(dir, existing.fileName));
                }

                if (!string.IsNullOrEmpty(model)) manifest.model = model;
                if (!string.IsNullOrEmpty(voice)) manifest.voice = voice;
                manifest.storyId = storyId;
                manifest.lang = lang;
                manifest.updatedAtUnixMs = now;

                var audioPath = Path.Combine(dir, fileName);
                WriteBytesAtomicUnsafe(audioPath, bytes);

                manifest.lines[lineId] = new OfflineLineEntry
                {
                    lineId = lineId,
                    fileName = fileName,
                    mime = normalizedMime,
                    textHash = textHash,
                    bytes = bytes.Length,
                    lastUsedUnixMs = now,
                    pinned = pinned
                };

                WriteManifestAtomicUnsafe(dir, manifest);

                EnforceMaxBytesUnsafe(storyId, lang, lineId);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<OfflineManifest> GetManifestAsync(string storyId, string lang, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(storyId) || string.IsNullOrWhiteSpace(lang)) return null;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                return ReadManifestUnsafe(GetStoryLangDirectory(storyId, lang));
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task SaveManifestAsync(OfflineManifest manifest, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var dir = GetStoryLangDirectory(manifest.storyId, manifest.lang);
                Directory.CreateDirectory(dir);
                if (manifest.lines == null)
                    manifest.lines = new Dictionary<string, OfflineLineEntry>(StringComparer.Ordinal);
                if (manifest.updatedAtUnixMs <= 0)
                    manifest.updatedAtUnixMs = _utcNowUnixMs();
                WriteManifestAtomicUnsafe(dir, manifest);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<OfflineStorySummary>> ListStoriesAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var manifests = LoadAllManifestsUnsafe();
                var list = new List<OfflineStorySummary>(manifests.Count);
                for (var i = 0; i < manifests.Count; i++)
                {
                    list.Add(OfflineAudioHelpers.ToSummary(manifests[i].Manifest));
                }
                return list;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<long> TotalBytesAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var manifests = LoadAllManifestsUnsafe();
                long total = 0;
                for (var i = 0; i < manifests.Count; i++)
                {
                    var lines = manifests[i].Manifest.lines;
                    if (lines == null) continue;
                    foreach (var entry in lines.Values)
                    {
                        if (entry != null) total += Math.Max(0, entry.bytes);
                    }
                }
                return total;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task DeleteStoryAsync(string storyId, string lang, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(storyId) || string.IsNullOrWhiteSpace(lang)) return;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var dir = GetStoryLangDirectory(storyId, lang);
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
                CleanupEmptyStoryDirUnsafe(Path.GetDirectoryName(dir));
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task DeleteAllAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (Directory.Exists(_offlineRoot))
                {
                    Directory.Delete(_offlineRoot, true);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        string GetStoryLangDirectory(string storyId, string lang)
        {
            var safeStory = OfflineAudioHelpers.SanitizeSegment(storyId, nameof(storyId));
            var safeLang = OfflineAudioHelpers.SanitizeSegment(lang, nameof(lang));
            return Path.Combine(_offlineRoot, safeStory, safeLang);
        }

        static OfflineManifest ReadManifestUnsafe(string dir)
        {
            var path = Path.Combine(dir, ManifestFileName);
            if (!File.Exists(path)) return null;
            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var manifest = JsonConvert.DeserializeObject<OfflineManifest>(json);
                if (manifest != null && manifest.lines == null)
                    manifest.lines = new Dictionary<string, OfflineLineEntry>(StringComparer.Ordinal);
                return manifest;
            }
            catch
            {
                return null;
            }
        }

        static void WriteManifestAtomicUnsafe(string dir, OfflineManifest manifest)
        {
            Directory.CreateDirectory(dir);
            var json = JsonConvert.SerializeObject(manifest, JsonSettings);
            var bytes = Encoding.UTF8.GetBytes(json);
            WriteBytesAtomicUnsafe(Path.Combine(dir, ManifestFileName), bytes);
        }

        void WriteManifestOrCleanupUnsafe(string dir, OfflineManifest manifest)
        {
            if (manifest.lines == null || manifest.lines.Count == 0)
            {
                DeleteFileQuietly(Path.Combine(dir, ManifestFileName));
                try
                {
                    if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0)
                    {
                        Directory.Delete(dir, false);
                        CleanupEmptyStoryDirUnsafe(Path.GetDirectoryName(dir));
                    }
                }
                catch { /* best effort cleanup */ }
            }
            else
            {
                WriteManifestAtomicUnsafe(dir, manifest);
            }
        }

        static void WriteBytesAtomicUnsafe(string targetPath, byte[] bytes)
        {
            var tmpPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tmpPath, bytes);
                if (File.Exists(targetPath))
                {
                    try
                    {
                        File.Replace(tmpPath, targetPath, null);
                    }
                    catch
                    {
                        File.Delete(targetPath);
                        File.Move(tmpPath, targetPath);
                    }
                }
                else
                {
                    File.Move(tmpPath, targetPath);
                }
            }
            finally
            {
                DeleteFileQuietly(tmpPath);
            }
        }

        static void DeleteFileQuietly(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { /* best effort */ }
        }

        void CleanupEmptyStoryDirUnsafe(string storyDir)
        {
            if (string.IsNullOrEmpty(storyDir)) return;
            try
            {
                if (Directory.Exists(storyDir) &&
                    !string.Equals(Path.GetFullPath(storyDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                                   Path.GetFullPath(_offlineRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                                   StringComparison.OrdinalIgnoreCase) &&
                    Directory.GetFileSystemEntries(storyDir).Length == 0)
                {
                    Directory.Delete(storyDir, false);
                }
            }
            catch { /* best effort */ }
        }

        sealed class LoadedManifest
        {
            public string Dir;
            public OfflineManifest Manifest;
            public bool Dirty;
        }

        sealed class EvictionCandidate
        {
            public LoadedManifest Owner;
            public string LineId;
            public OfflineLineEntry Entry;
            public bool IsJustWritten;
        }

        List<LoadedManifest> LoadAllManifestsUnsafe()
        {
            var result = new List<LoadedManifest>();
            if (!Directory.Exists(_offlineRoot)) return result;

            foreach (var storyDir in Directory.EnumerateDirectories(_offlineRoot))
            {
                foreach (var langDir in Directory.EnumerateDirectories(storyDir))
                {
                    var manifest = ReadManifestUnsafe(langDir);
                    if (manifest != null)
                    {
                        result.Add(new LoadedManifest { Dir = langDir, Manifest = manifest });
                    }
                }
            }
            return result;
        }

        void EnforceMaxBytesUnsafe(string protectedStoryId, string protectedLang, string protectedLineId)
        {
            var manifests = LoadAllManifestsUnsafe();
            long totalBytes = 0;
            var candidates = new List<EvictionCandidate>();

            for (var i = 0; i < manifests.Count; i++)
            {
                var lm = manifests[i];
                if (lm.Manifest.lines == null) continue;
                foreach (var kv in lm.Manifest.lines)
                {
                    var entry = kv.Value;
                    if (entry == null) continue;
                    var size = Math.Max(0, entry.bytes);
                    totalBytes += size;
                    var isJustWritten =
                        string.Equals(lm.Manifest.storyId, protectedStoryId, StringComparison.Ordinal) &&
                        string.Equals(lm.Manifest.lang, protectedLang, StringComparison.Ordinal) &&
                        string.Equals(kv.Key, protectedLineId, StringComparison.Ordinal);

                    candidates.Add(new EvictionCandidate
                    {
                        Owner = lm,
                        LineId = kv.Key,
                        Entry = entry,
                        IsJustWritten = isJustWritten
                    });
                }
            }

            if (totalBytes <= MaxBytes) return;

            // Sort:
            // 1) Never evict the just-written entry until all other entries are evicted.
            // 2) Evict non-pinned entries before pinned entries.
            // 3) Evict oldest lastUsedUnixMs first.
            // 4) Tie-break deterministically by storyId, lang, lineId.
            candidates.Sort((a, b) =>
            {
                var cmp = a.IsJustWritten.CompareTo(b.IsJustWritten);
                if (cmp != 0) return cmp;
                cmp = a.Entry.pinned.CompareTo(b.Entry.pinned);
                if (cmp != 0) return cmp;
                cmp = a.Entry.lastUsedUnixMs.CompareTo(b.Entry.lastUsedUnixMs);
                if (cmp != 0) return cmp;
                cmp = string.CompareOrdinal(a.Owner.Manifest.storyId, b.Owner.Manifest.storyId);
                if (cmp != 0) return cmp;
                cmp = string.CompareOrdinal(a.Owner.Manifest.lang, b.Owner.Manifest.lang);
                if (cmp != 0) return cmp;
                return string.CompareOrdinal(a.LineId, b.LineId);
            });

            var now = _utcNowUnixMs();
            for (var i = 0; i < candidates.Count && totalBytes > MaxBytes; i++)
            {
                var c = candidates[i];
                if (!string.IsNullOrEmpty(c.Entry.fileName))
                {
                    DeleteFileQuietly(Path.Combine(c.Owner.Dir, c.Entry.fileName));
                }
                c.Owner.Manifest.lines.Remove(c.LineId);
                c.Owner.Manifest.complete = false;
                c.Owner.Manifest.updatedAtUnixMs = now;
                c.Owner.Dirty = true;
                totalBytes -= Math.Max(0, c.Entry.bytes);
            }

            for (var i = 0; i < manifests.Count; i++)
            {
                if (manifests[i].Dirty)
                {
                    WriteManifestOrCleanupUnsafe(manifests[i].Dir, manifests[i].Manifest);
                }
            }
        }
    }
}
