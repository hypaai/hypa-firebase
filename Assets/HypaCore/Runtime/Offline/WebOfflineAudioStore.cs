using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace HypaCore.Offline
{
    /// <summary>
    /// WebGL <see cref="IOfflineAudioStore"/> backed by the Browser Cache API
    /// (<c>caches.open("hypa-offline-audio-v1")</c>) via <c>HypaOfflineAudio.jslib</c> and <c>offline-audio.js</c>,
    /// keeping audio blobs out of Emscripten IDBFS / WASM memory and shareable with the Service Worker.
    /// </summary>
    public sealed class WebOfflineAudioStore : IOfflineAudioStore
    {
        public long MaxBytes { get; }

        public WebOfflineAudioStore(long maxBytes = IOfflineAudioStore.DefaultMaxBytes)
        {
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes), "MaxBytes must be positive.");
            MaxBytes = maxBytes;
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        const string ReceiverObjectName = "HypaOfflineAudioBridge";
        const string ReceiverMethodName = nameof(HypaOfflineAudioReceiver.OnBridgeResponse);

        [DllImport("__Internal")]
        static extern void HypaOfflineAudio_Invoke(
            int requestId,
            string method,
            string payloadJson,
            string gameObject,
            string callbackMethod);

        static readonly Dictionary<int, TaskCompletionSource<string>> Pending = new Dictionary<int, TaskCompletionSource<string>>();
        static int _nextRequestId;
        static HypaOfflineAudioReceiver _receiver;

        sealed class BridgeResponse
        {
            public int id;
            public bool ok;
            public string resultJson;
            public string error;
        }

        sealed class TryGetResult
        {
            public string bytesBase64;
            public string mime;
        }

        sealed class HypaOfflineAudioReceiver : MonoBehaviour
        {
            public void OnBridgeResponse(string messageJson)
            {
                if (string.IsNullOrEmpty(messageJson)) return;
                BridgeResponse response;
                try
                {
                    response = JsonConvert.DeserializeObject<BridgeResponse>(messageJson);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"HypaOfflineAudio: malformed bridge response ({e.GetType().Name}).");
                    return;
                }

                if (response == null) return;
                if (!Pending.TryGetValue(response.id, out var tcs)) return;
                Pending.Remove(response.id);

                if (response.ok)
                    tcs.TrySetResult(response.resultJson);
                else
                    tcs.TrySetException(new InvalidOperationException(response.error ?? "HypaOfflineAudio JS error"));
            }
        }

        static void EnsureReceiver()
        {
            if (_receiver != null) return;
            var existing = GameObject.Find(ReceiverObjectName);
            if (existing != null)
            {
                _receiver = existing.GetComponent<HypaOfflineAudioReceiver>() ?? existing.AddComponent<HypaOfflineAudioReceiver>();
                return;
            }
            var go = new GameObject(ReceiverObjectName);
            go.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(go);
            _receiver = go.AddComponent<HypaOfflineAudioReceiver>();
        }

        static Task<string> InvokeAsync(string method, object payload, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EnsureReceiver();

            var requestId = ++_nextRequestId;
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Pending[requestId] = tcs;

            if (ct.CanBeCanceled)
            {
                ct.Register(() =>
                {
                    if (Pending.Remove(requestId))
                        tcs.TrySetCanceled(ct);
                });
            }

            var payloadJson = payload == null ? "{}" : JsonConvert.SerializeObject(payload);
            HypaOfflineAudio_Invoke(requestId, method, payloadJson, ReceiverObjectName, ReceiverMethodName);
            return tcs.Task;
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
            if (string.IsNullOrWhiteSpace(storyId) || string.IsNullOrWhiteSpace(lang) || string.IsNullOrWhiteSpace(lineId))
                return null;

            var json = await InvokeAsync("tryGetLine", new
            {
                storyId,
                lang,
                lineId,
                expectedTextHash,
                expectedModel,
                expectedVoice
            }, ct);

            if (string.IsNullOrEmpty(json) || json == "null") return null;
            var res = JsonConvert.DeserializeObject<TryGetResult>(json);
            if (res == null || string.IsNullOrEmpty(res.bytesBase64)) return null;
            var bytes = Convert.FromBase64String(res.bytesBase64);
            return new OfflineAudioData(bytes, res.mime);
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
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            await InvokeAsync("putLine", new
            {
                storyId,
                lang,
                lineId,
                textHash,
                model,
                voice,
                bytesBase64 = Convert.ToBase64String(bytes),
                mime = OfflineAudioHelpers.NormalizeMime(mime),
                pinned,
                maxBytes = MaxBytes
            }, ct);
        }

        public async Task<OfflineManifest> GetManifestAsync(string storyId, string lang, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(storyId) || string.IsNullOrWhiteSpace(lang)) return null;
            var json = await InvokeAsync("getManifest", new { storyId, lang }, ct);
            if (string.IsNullOrEmpty(json) || json == "null") return null;
            var manifest = JsonConvert.DeserializeObject<OfflineManifest>(json);
            if (manifest != null && manifest.lines == null)
                manifest.lines = new Dictionary<string, OfflineLineEntry>(StringComparer.Ordinal);
            return manifest;
        }

        public async Task SaveManifestAsync(OfflineManifest manifest, CancellationToken ct = default)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            await InvokeAsync("saveManifest", new { manifest }, ct);
        }

        public async Task<IReadOnlyList<OfflineStorySummary>> ListStoriesAsync(CancellationToken ct = default)
        {
            var json = await InvokeAsync("listStories", null, ct);
            if (string.IsNullOrEmpty(json) || json == "null")
                return Array.Empty<OfflineStorySummary>();
            var list = JsonConvert.DeserializeObject<List<OfflineStorySummary>>(json);
            return (IReadOnlyList<OfflineStorySummary>)list ?? Array.Empty<OfflineStorySummary>();
        }

        public async Task<long> TotalBytesAsync(CancellationToken ct = default)
        {
            var json = await InvokeAsync("totalBytes", null, ct);
            if (string.IsNullOrEmpty(json) || json == "null") return 0L;
            return JsonConvert.DeserializeObject<long>(json);
        }

        public async Task DeleteStoryAsync(string storyId, string lang, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(storyId) || string.IsNullOrWhiteSpace(lang)) return;
            await InvokeAsync("deleteStory", new { storyId, lang }, ct);
        }

        public async Task DeleteAllAsync(CancellationToken ct = default)
        {
            await InvokeAsync("deleteAll", null, ct);
        }
#else
        public Task<OfflineAudioData> TryGetLineAsync(
            string storyId,
            string lang,
            string lineId,
            string expectedTextHash,
            string expectedModel,
            string expectedVoice,
            CancellationToken ct = default)
            => throw new PlatformNotSupportedException("WebOfflineAudioStore is only supported in WebGL player builds.");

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
            => throw new PlatformNotSupportedException("WebOfflineAudioStore is only supported in WebGL player builds.");

        public Task<OfflineManifest> GetManifestAsync(string storyId, string lang, CancellationToken ct = default)
            => throw new PlatformNotSupportedException("WebOfflineAudioStore is only supported in WebGL player builds.");

        public Task SaveManifestAsync(OfflineManifest manifest, CancellationToken ct = default)
            => throw new PlatformNotSupportedException("WebOfflineAudioStore is only supported in WebGL player builds.");

        public Task<IReadOnlyList<OfflineStorySummary>> ListStoriesAsync(CancellationToken ct = default)
            => throw new PlatformNotSupportedException("WebOfflineAudioStore is only supported in WebGL player builds.");

        public Task<long> TotalBytesAsync(CancellationToken ct = default)
            => throw new PlatformNotSupportedException("WebOfflineAudioStore is only supported in WebGL player builds.");

        public Task DeleteStoryAsync(string storyId, string lang, CancellationToken ct = default)
            => throw new PlatformNotSupportedException("WebOfflineAudioStore is only supported in WebGL player builds.");

        public Task DeleteAllAsync(CancellationToken ct = default)
            => throw new PlatformNotSupportedException("WebOfflineAudioStore is only supported in WebGL player builds.");
#endif
    }
}
