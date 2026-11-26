using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Offline;

namespace HypaStories
{
    /// <summary>
    /// Bridges HypaCore's <see cref="IOfflineAudioStore"/> to Stories' offline components:
    /// <see cref="IVoicePersistentCache"/> (StoryVoice cache-first &amp; auto-cache),
    /// <see cref="IOfflineLineSink"/> (StoryOfflineDownloader), and
    /// <see cref="IOfflineStorageViewModel"/> (OfflineSettingsView).
    /// </summary>
    public sealed class OfflineAudioStoreAdapter : IVoicePersistentCache, IOfflineLineSink, IOfflineStorageViewModel
    {
        readonly IOfflineAudioStore _store;

        public OfflineAudioStoreAdapter(IOfflineAudioStore store = null)
        {
            _store = store ?? OfflineAudioStore.Current;
        }

        // ---------- IVoicePersistentCache (StoryVoice) ----------

        public async Task<(byte[] bytes, string mime)?> TryLoadAsync(
            string storyId,
            string langCode,
            string lineId,
            string text,
            string model,
            string voice,
            CancellationToken ct)
        {
            if (string.IsNullOrEmpty(storyId) || string.IsNullOrEmpty(langCode) || string.IsNullOrEmpty(text))
                return null;
            var hash = OfflineTextHash.Compute(text);
            var effectiveLineId = string.IsNullOrEmpty(lineId) ? "text-" + hash.Substring(0, 16) : lineId;
            var hit = await _store.TryGetLineAsync(storyId, langCode, effectiveLineId, hash, model, voice, ct).ConfigureAwait(false);
            if (hit == null || hit.Bytes == null || hit.Bytes.Length == 0) return null;
            return (hit.Bytes, hit.Mime);
        }

        public Task SaveAsync(
            string storyId,
            string langCode,
            string lineId,
            string text,
            string model,
            string voice,
            byte[] bytes,
            string mime,
            CancellationToken ct)
        {
            if (string.IsNullOrEmpty(storyId) || string.IsNullOrEmpty(langCode) || string.IsNullOrEmpty(text) || bytes == null || bytes.Length == 0)
                return Task.CompletedTask;
            var hash = OfflineTextHash.Compute(text);
            var effectiveLineId = string.IsNullOrEmpty(lineId) ? "text-" + hash.Substring(0, 16) : lineId;
            // Auto-cached lines played online are non-pinned so LRU eviction frees them before explicit downloads.
            return _store.PutLineAsync(storyId, langCode, effectiveLineId, hash, model, voice, bytes, mime, pinned: false, ct);
        }

        // ---------- IOfflineLineSink (StoryOfflineDownloader) ----------

        public async Task<bool> HasLineAsync(
            string storyId,
            string lang,
            string lineId,
            string textHash,
            string model,
            string voice,
            CancellationToken ct)
        {
            var hit = await _store.TryGetLineAsync(storyId, lang, lineId, textHash, model, voice, ct).ConfigureAwait(false);
            return hit != null && hit.Bytes != null && hit.Bytes.Length > 0;
        }

        public Task SaveLineAsync(
            string storyId,
            string lang,
            string lineId,
            string textHash,
            string model,
            string voice,
            byte[] audioBytes,
            string mime,
            CancellationToken ct)
        {
            return _store.PutLineAsync(storyId, lang, lineId, textHash, model, voice, audioBytes, mime, pinned: true, ct);
        }

        public async Task MarkCompleteAsync(
            string storyId,
            string lang,
            string model,
            string voice,
            int lineCount,
            CancellationToken ct)
        {
            var manifest = await _store.GetManifestAsync(storyId, lang, ct).ConfigureAwait(false)
                ?? new OfflineManifest { storyId = storyId, lang = lang };
            if (!string.IsNullOrEmpty(model)) manifest.model = model;
            if (!string.IsNullOrEmpty(voice)) manifest.voice = voice;
            manifest.complete = true;
            manifest.updatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await _store.SaveManifestAsync(manifest, ct).ConfigureAwait(false);
        }

        public async Task<(bool complete, string model, string voice)> GetStatusAsync(
            string storyId,
            string lang,
            CancellationToken ct)
        {
            var manifest = await _store.GetManifestAsync(storyId, lang, ct).ConfigureAwait(false);
            if (manifest == null) return (false, null, null);
            return (manifest.complete, manifest.model, manifest.voice);
        }

        // ---------- IOfflineStorageViewModel (OfflineSettingsView) ----------

        public long MaxBytes => _store.MaxBytes;

        public Task<long> GetTotalBytesAsync(CancellationToken ct) => _store.TotalBytesAsync(ct);

        public async Task<IReadOnlyList<OfflineStoryItem>> ListDownloadedAsync(CancellationToken ct)
        {
            var summaries = await _store.ListStoriesAsync(ct).ConfigureAwait(false);
            var list = new List<OfflineStoryItem>(summaries.Count);
            for (var i = 0; i < summaries.Count; i++)
            {
                var s = summaries[i];
                var story = StoryLibrary.Find(s.storyId);
                var lang = StoryLanguages.Find(s.lang);
                var title = story != null ? story.Title.Replace('\n', ' ') : s.storyId;
                var langName = lang != null ? lang.Name : s.lang;
                list.Add(new OfflineStoryItem(s.storyId, title, s.lang, langName, s.totalBytes, s.complete));
            }
            return list;
        }

        public Task DeleteAsync(string storyId, string langCode, CancellationToken ct)
            => _store.DeleteStoryAsync(storyId, langCode, ct);

        public Task DeleteAllAsync(CancellationToken ct)
            => _store.DeleteAllAsync(ct);
    }
}
