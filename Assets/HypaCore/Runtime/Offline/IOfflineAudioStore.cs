using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HypaCore.Offline
{
    /// <summary>
    /// Persistent offline TTS audio cache with global LRU eviction capped at <see cref="MaxBytes"/>.
    /// </summary>
    public interface IOfflineAudioStore
    {
        /// <summary>Default 300 MB global cache cap.</summary>
        const long DefaultMaxBytes = 300L * 1024 * 1024;

        /// <summary>Maximum total bytes allowed across all cached stories and lines.</summary>
        long MaxBytes { get; }

        /// <summary>
        /// Looks up a cached audio line. Returns <c>null</c> on miss, text hash mismatch, or voice/model mismatch
        /// when <paramref name="expectedModel"/> / <paramref name="expectedVoice"/> are non-empty.
        /// Updates <see cref="OfflineLineEntry.lastUsedUnixMs"/> on hit.
        /// </summary>
        Task<OfflineAudioData> TryGetLineAsync(
            string storyId,
            string lang,
            string lineId,
            string expectedTextHash,
            string expectedModel,
            string expectedVoice,
            CancellationToken ct = default);

        /// <summary>
        /// Persists audio bytes, updates the story manifest, and enforces <see cref="MaxBytes"/> LRU eviction across
        /// all stories/lines (evicting oldest non-pinned entries before pinned entries, then oldest overall).
        /// </summary>
        Task PutLineAsync(
            string storyId,
            string lang,
            string lineId,
            string textHash,
            string model,
            string voice,
            byte[] bytes,
            string mime,
            bool pinned,
            CancellationToken ct = default);

        /// <summary>Reads the manifest for <c>(storyId, lang)</c>, or <c>null</c> if none exists.</summary>
        Task<OfflineManifest> GetManifestAsync(string storyId, string lang, CancellationToken ct = default);

        /// <summary>Persists an <see cref="OfflineManifest"/> atomically.</summary>
        Task SaveManifestAsync(OfflineManifest manifest, CancellationToken ct = default);

        /// <summary>Lists summaries for all cached <c>(storyId, lang)</c> bundles.</summary>
        Task<IReadOnlyList<OfflineStorySummary>> ListStoriesAsync(CancellationToken ct = default);

        /// <summary>Total bytes currently stored across all cached audio lines.</summary>
        Task<long> TotalBytesAsync(CancellationToken ct = default);

        /// <summary>Deletes all cached audio and the manifest for <c>(storyId, lang)</c>.</summary>
        Task DeleteStoryAsync(string storyId, string lang, CancellationToken ct = default);

        /// <summary>Deletes all cached stories, manifests, and audio files.</summary>
        Task DeleteAllAsync(CancellationToken ct = default);
    }
}
