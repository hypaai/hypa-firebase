using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace HypaCore.Offline
{
    /// <summary>Metadata for a single cached TTS audio line in an <see cref="OfflineManifest"/>.</summary>
    [Serializable]
    public sealed class OfflineLineEntry
    {
        public string lineId;
        public string fileName;
        public string mime;
        public string textHash;
        public long bytes;
        public long lastUsedUnixMs;
        public bool pinned;
    }

    /// <summary>Manifest for one <c>(storyId, lang)</c> offline audio cache directory.</summary>
    [Serializable]
    public sealed class OfflineManifest
    {
        public string storyId;
        public string lang;
        public string model;
        public string voice;
        public long updatedAtUnixMs;
        public bool complete;
        public Dictionary<string, OfflineLineEntry> lines = new Dictionary<string, OfflineLineEntry>(StringComparer.Ordinal);
    }

    /// <summary>Summary of a cached <c>(storyId, lang)</c> bundle for UI and storage management.</summary>
    [Serializable]
    public sealed class OfflineStorySummary
    {
        public string storyId;
        public string lang;
        public long totalBytes;
        public int lineCount;
        public bool complete;
        public string model;
        public string voice;
        public long updatedAtUnixMs;
    }

    /// <summary>Raw audio payload and MIME type returned on a cache hit.</summary>
    public sealed class OfflineAudioData
    {
        public byte[] Bytes { get; }
        public string Mime { get; }

        public OfflineAudioData(byte[] bytes, string mime)
        {
            Bytes = bytes ?? throw new ArgumentNullException(nameof(bytes));
            Mime = string.IsNullOrEmpty(mime) ? "audio/mpeg" : mime;
        }
    }

    /// <summary>Deterministic SHA-256 lowercase hex hash for line text invalidation.</summary>
    public static class OfflineTextHash
    {
        public static string Compute(string text)
        {
            var input = Encoding.UTF8.GetBytes(text ?? string.Empty);
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(input);
                var sb = new StringBuilder(hash.Length * 2);
                for (var i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }
    }

    internal static class OfflineAudioHelpers
    {
        public static string ExtensionForMime(string mime)
        {
            if (string.IsNullOrWhiteSpace(mime)) return "mp3";
            var clean = mime.Split(';')[0].Trim().ToLowerInvariant();
            switch (clean)
            {
                case "audio/wav":
                case "audio/x-wav":
                case "audio/wave":
                    return "wav";
                case "audio/ogg":
                case "application/ogg":
                    return "ogg";
                default:
                    return "mp3";
            }
        }

        public static string NormalizeMime(string mime)
        {
            return string.IsNullOrWhiteSpace(mime) ? "audio/mpeg" : mime.Trim();
        }

        public static string SanitizeSegment(string value, string paramName)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException("Value cannot be null or empty.", paramName);

            var trimmed = value.Trim();
            if (trimmed == "." || trimmed == "..")
                throw new ArgumentException("Invalid path segment.", paramName);

            var sb = new StringBuilder(trimmed.Length);
            for (var i = 0; i < trimmed.Length; i++)
            {
                var c = trimmed[i];
                if (c == '/' || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|' || c < 32)
                    sb.Append('_');
                else
                    sb.Append(c);
            }
            return sb.ToString();
        }

        public static bool ModelOrVoiceMismatch(OfflineManifest manifest, string expectedModel, string expectedVoice)
        {
            if (manifest == null) return true;
            if (!string.IsNullOrEmpty(expectedModel) && !string.Equals(manifest.model, expectedModel, StringComparison.Ordinal))
                return true;
            if (!string.IsNullOrEmpty(expectedVoice) && !string.Equals(manifest.voice, expectedVoice, StringComparison.Ordinal))
                return true;
            return false;
        }

        public static bool ShouldInvalidateForVoiceOrModelChange(OfflineManifest manifest, string model, string voice)
        {
            if (manifest == null) return false;
            if (!string.IsNullOrEmpty(model) && !string.IsNullOrEmpty(manifest.model) && !string.Equals(manifest.model, model, StringComparison.Ordinal))
                return true;
            if (!string.IsNullOrEmpty(voice) && !string.IsNullOrEmpty(manifest.voice) && !string.Equals(manifest.voice, voice, StringComparison.Ordinal))
                return true;
            return false;
        }

        public static OfflineStorySummary ToSummary(OfflineManifest manifest)
        {
            long totalBytes = 0;
            int lineCount = 0;
            if (manifest.lines != null)
            {
                lineCount = manifest.lines.Count;
                foreach (var entry in manifest.lines.Values)
                {
                    if (entry != null) totalBytes += Math.Max(0, entry.bytes);
                }
            }

            return new OfflineStorySummary
            {
                storyId = manifest.storyId,
                lang = manifest.lang,
                totalBytes = totalBytes,
                lineCount = lineCount,
                complete = manifest.complete,
                model = manifest.model,
                voice = manifest.voice,
                updatedAtUnixMs = manifest.updatedAtUnixMs
            };
        }

        public static long DefaultUtcNowUnixMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }
}
