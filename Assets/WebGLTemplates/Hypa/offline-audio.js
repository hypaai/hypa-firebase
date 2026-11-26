(function (global) {
  "use strict";

  var CACHE_NAME = "hypa-offline-audio-v1";
  var URL_PREFIX = "/__hypa_offline__/offline/";
  var MANIFEST_SUFFIX = "/manifest.json";
  var DEFAULT_MAX_BYTES = 300 * 1024 * 1024;

  var opQueue = Promise.resolve();

  function enqueue(fn) {
    var next = opQueue.then(fn, fn);
    opQueue = next.then(function () {}, function () {});
    return next;
  }

  function hasCacheApi() {
    return typeof caches !== "undefined" && caches && typeof caches.open === "function";
  }

  function originBase() {
    if (global.location && global.location.origin && global.location.origin !== "null") {
      return global.location.origin;
    }
    return "https://hypa.local";
  }

  function sanitizeSegment(value) {
    if (typeof value !== "string" || !value.trim()) {
      throw new Error("Invalid offline cache path segment.");
    }
    var trimmed = value.trim();
    if (trimmed === "." || trimmed === "..") {
      throw new Error("Invalid offline cache path segment.");
    }
    return trimmed.replace(/[\/\\:*?"<>|\x00-\x1f]/g, "_");
  }

  function extensionForMime(mime) {
    if (!mime || typeof mime !== "string") return "mp3";
    var clean = mime.split(";")[0].trim().toLowerCase();
    if (clean === "audio/wav" || clean === "audio/x-wav" || clean === "audio/wave") return "wav";
    if (clean === "audio/ogg" || clean === "application/ogg") return "ogg";
    return "mp3";
  }

  function normalizeMime(mime) {
    return mime && typeof mime === "string" && mime.trim() ? mime.trim() : "audio/mpeg";
  }

  function storyPrefixUrl(storyId, lang) {
    var s = encodeURIComponent(sanitizeSegment(storyId));
    var l = encodeURIComponent(sanitizeSegment(lang));
    return originBase() + URL_PREFIX + s + "/" + l + "/";
  }

  function manifestUrl(storyId, lang) {
    return storyPrefixUrl(storyId, lang) + "manifest.json";
  }

  function audioUrl(storyId, lang, fileName) {
    return storyPrefixUrl(storyId, lang) + encodeURIComponent(fileName);
  }

  function base64ToUint8Array(base64) {
    if (!base64) return new Uint8Array(0);
    var binary = atob(base64);
    var len = binary.length;
    var bytes = new Uint8Array(len);
    for (var i = 0; i < len; i++) {
      bytes[i] = binary.charCodeAt(i);
    }
    return bytes;
  }

  function uint8ArrayToBase64(bytes) {
    var chunkSize = 0x8000;
    var chunks = [];
    for (var i = 0; i < bytes.length; i += chunkSize) {
      var sub = bytes.subarray(i, Math.min(i + chunkSize, bytes.length));
      chunks.push(String.fromCharCode.apply(null, sub));
    }
    return btoa(chunks.join(""));
  }

  async function openCache() {
    return await caches.open(CACHE_NAME);
  }

  async function readManifestFromCache(cache, url) {
    var resp = await cache.match(url);
    if (!resp) return null;
    try {
      var manifest = await resp.json();
      if (manifest && !manifest.lines) manifest.lines = {};
      return manifest;
    } catch (_) {
      return null;
    }
  }

  async function writeManifestToCache(cache, url, manifest) {
    var body = JSON.stringify(manifest);
    var resp = new Response(body, {
      headers: {
        "Content-Type": "application/json; charset=utf-8",
        "Cache-Control": "no-store"
      }
    });
    await cache.put(url, resp);
  }

  async function loadAllManifests(cache) {
    var keys = await cache.keys();
    var prefix = originBase() + URL_PREFIX;
    var results = [];
    for (var i = 0; i < keys.length; i++) {
      var url = keys[i].url;
      if (url.indexOf(prefix) === 0 && url.endsWith(MANIFEST_SUFFIX)) {
        var manifest = await readManifestFromCache(cache, url);
        if (manifest) {
          results.push({ url: url, manifest: manifest, dirty: false });
        }
      }
    }
    return results;
  }

  function toSummary(manifest) {
    var totalBytes = 0;
    var lineCount = 0;
    var lines = manifest.lines || {};
    var ids = Object.keys(lines);
    lineCount = ids.length;
    for (var i = 0; i < ids.length; i++) {
      var entry = lines[ids[i]];
      if (entry && entry.bytes > 0) totalBytes += entry.bytes;
    }
    return {
      storyId: manifest.storyId || "",
      lang: manifest.lang || "",
      totalBytes: totalBytes,
      lineCount: lineCount,
      complete: Boolean(manifest.complete),
      model: manifest.model || "",
      voice: manifest.voice || "",
      updatedAtUnixMs: manifest.updatedAtUnixMs || 0
    };
  }

  async function enforceMaxBytes(cache, maxBytes, protectedStoryId, protectedLang, protectedLineId) {
    var limit = typeof maxBytes === "number" && maxBytes > 0 ? maxBytes : DEFAULT_MAX_BYTES;
    var manifests = await loadAllManifests(cache);
    var total = 0;
    var candidates = [];

    for (var i = 0; i < manifests.length; i++) {
      var owner = manifests[i];
      var lines = owner.manifest.lines || {};
      var lineIds = Object.keys(lines);
      for (var j = 0; j < lineIds.length; j++) {
        var lid = lineIds[j];
        var entry = lines[lid];
        if (!entry) continue;
        var size = entry.bytes > 0 ? entry.bytes : 0;
        total += size;
        candidates.push({
          owner: owner,
          lineId: lid,
          entry: entry,
          isJustWritten:
            owner.manifest.storyId === protectedStoryId &&
            owner.manifest.lang === protectedLang &&
            lid === protectedLineId
        });
      }
    }

    if (total <= limit) return;

    candidates.sort(function (a, b) {
      if (a.isJustWritten !== b.isJustWritten) return a.isJustWritten ? 1 : -1;
      var aPinned = Boolean(a.entry.pinned);
      var bPinned = Boolean(b.entry.pinned);
      if (aPinned !== bPinned) return aPinned ? 1 : -1;
      var aTs = a.entry.lastUsedUnixMs || 0;
      var bTs = b.entry.lastUsedUnixMs || 0;
      if (aTs !== bTs) return aTs - bTs;
      if (a.owner.manifest.storyId !== b.owner.manifest.storyId) {
        return a.owner.manifest.storyId < b.owner.manifest.storyId ? -1 : 1;
      }
      if (a.owner.manifest.lang !== b.owner.manifest.lang) {
        return a.owner.manifest.lang < b.owner.manifest.lang ? -1 : 1;
      }
      return a.lineId < b.lineId ? -1 : (a.lineId > b.lineId ? 1 : 0);
    });

    var now = Date.now();
    for (var k = 0; k < candidates.length && total > limit; k++) {
      var c = candidates[k];
      if (c.entry.fileName) {
        await cache.delete(audioUrl(c.owner.manifest.storyId, c.owner.manifest.lang, c.entry.fileName));
      }
      delete c.owner.manifest.lines[c.lineId];
      c.owner.manifest.complete = false;
      c.owner.manifest.updatedAtUnixMs = now;
      c.owner.dirty = true;
      total -= c.entry.bytes > 0 ? c.entry.bytes : 0;
    }

    for (var m = 0; m < manifests.length; m++) {
      if (!manifests[m].dirty) continue;
      var remaining = Object.keys(manifests[m].manifest.lines || {}).length;
      if (remaining === 0) {
        await cache.delete(manifests[m].url);
      } else {
        await writeManifestToCache(cache, manifests[m].url, manifests[m].manifest);
      }
    }
  }

  var api = {
    CACHE_NAME: CACHE_NAME,

    tryGetLine: function (args) {
      return enqueue(async function () {
        if (!hasCacheApi()) return null;
        if (!args || !args.storyId || !args.lang || !args.lineId) return null;

        var cache = await openCache();
        var mUrl = manifestUrl(args.storyId, args.lang);
        var manifest = await readManifestFromCache(cache, mUrl);
        if (!manifest || !manifest.lines) return null;

        if (args.expectedModel && manifest.model !== args.expectedModel) return null;
        if (args.expectedVoice && manifest.voice !== args.expectedVoice) return null;

        var entry = manifest.lines[args.lineId];
        if (!entry || !entry.fileName) return null;
        if (args.expectedTextHash &&
            String(entry.textHash || "").toLowerCase() !== String(args.expectedTextHash).toLowerCase()) {
          return null;
        }

        var aUrl = audioUrl(args.storyId, args.lang, entry.fileName);
        var resp = await cache.match(aUrl);
        if (!resp) {
          delete manifest.lines[args.lineId];
          manifest.complete = false;
          manifest.updatedAtUnixMs = Date.now();
          if (Object.keys(manifest.lines).length === 0) {
            await cache.delete(mUrl);
          } else {
            await writeManifestToCache(cache, mUrl, manifest);
          }
          return null;
        }

        var buf = await resp.arrayBuffer();
        var bytes = new Uint8Array(buf);
        entry.bytes = bytes.byteLength;
        entry.lastUsedUnixMs = Date.now();
        await writeManifestToCache(cache, mUrl, manifest);

        return {
          bytesBase64: uint8ArrayToBase64(bytes),
          mime: entry.mime || "audio/mpeg"
        };
      });
    },

    putLine: function (args) {
      return enqueue(async function () {
        if (!hasCacheApi()) return null;
        var cache = await openCache();
        var mUrl = manifestUrl(args.storyId, args.lang);
        var manifest = (await readManifestFromCache(cache, mUrl)) || {
          storyId: args.storyId,
          lang: args.lang,
          model: "",
          voice: "",
          updatedAtUnixMs: 0,
          complete: false,
          lines: {}
        };
        if (!manifest.lines) manifest.lines = {};

        var modelChanged = args.model && manifest.model && manifest.model !== args.model;
        var voiceChanged = args.voice && manifest.voice && manifest.voice !== args.voice;
        if (modelChanged || voiceChanged) {
          var oldIds = Object.keys(manifest.lines);
          for (var i = 0; i < oldIds.length; i++) {
            var oldEntry = manifest.lines[oldIds[i]];
            if (oldEntry && oldEntry.fileName) {
              await cache.delete(audioUrl(args.storyId, args.lang, oldEntry.fileName));
            }
          }
          manifest.lines = {};
          manifest.complete = false;
        }

        var mime = normalizeMime(args.mime);
        var safeLineId = sanitizeSegment(args.lineId);
        var fileName = safeLineId + "." + extensionForMime(mime);

        var prev = manifest.lines[args.lineId];
        if (prev && prev.fileName && prev.fileName !== fileName) {
          await cache.delete(audioUrl(args.storyId, args.lang, prev.fileName));
        }

        var bytes = base64ToUint8Array(args.bytesBase64 || "");
        var aUrl = audioUrl(args.storyId, args.lang, fileName);
        await cache.put(
          aUrl,
          new Response(bytes, {
            headers: {
              "Content-Type": mime,
              "Content-Length": String(bytes.byteLength)
            }
          })
        );

        var now = Date.now();
        if (args.model) manifest.model = args.model;
        if (args.voice) manifest.voice = args.voice;
        manifest.storyId = args.storyId;
        manifest.lang = args.lang;
        manifest.updatedAtUnixMs = now;
        manifest.lines[args.lineId] = {
          lineId: args.lineId,
          fileName: fileName,
          mime: mime,
          textHash: args.textHash || "",
          bytes: bytes.byteLength,
          lastUsedUnixMs: now,
          pinned: Boolean(args.pinned)
        };

        await writeManifestToCache(cache, mUrl, manifest);
        await enforceMaxBytes(cache, args.maxBytes, args.storyId, args.lang, args.lineId);
        return null;
      });
    },

    getManifest: function (args) {
      return enqueue(async function () {
        if (!hasCacheApi()) return null;
        if (!args || !args.storyId || !args.lang) return null;
        var cache = await openCache();
        return await readManifestFromCache(cache, manifestUrl(args.storyId, args.lang));
      });
    },

    saveManifest: function (args) {
      return enqueue(async function () {
        if (!hasCacheApi()) return null;
        if (!args || !args.manifest) return null;
        var manifest = args.manifest;
        if (!manifest.lines) manifest.lines = {};
        if (!manifest.updatedAtUnixMs) manifest.updatedAtUnixMs = Date.now();
        var cache = await openCache();
        await writeManifestToCache(cache, manifestUrl(manifest.storyId, manifest.lang), manifest);
        return null;
      });
    },

    listStories: function () {
      return enqueue(async function () {
        if (!hasCacheApi()) return [];
        var cache = await openCache();
        var manifests = await loadAllManifests(cache);
        return manifests.map(function (m) { return toSummary(m.manifest); });
      });
    },

    totalBytes: function () {
      return enqueue(async function () {
        if (!hasCacheApi()) return 0;
        var cache = await openCache();
        var manifests = await loadAllManifests(cache);
        var total = 0;
        for (var i = 0; i < manifests.length; i++) {
          var lines = manifests[i].manifest.lines || {};
          var ids = Object.keys(lines);
          for (var j = 0; j < ids.length; j++) {
            var entry = lines[ids[j]];
            if (entry && entry.bytes > 0) total += entry.bytes;
          }
        }
        return total;
      });
    },

    deleteStory: function (args) {
      return enqueue(async function () {
        if (!hasCacheApi()) return null;
        if (!args || !args.storyId || !args.lang) return null;
        var cache = await openCache();
        var prefix = storyPrefixUrl(args.storyId, args.lang);
        var keys = await cache.keys();
        for (var i = 0; i < keys.length; i++) {
          if (keys[i].url.indexOf(prefix) === 0) {
            await cache.delete(keys[i]);
          }
        }
        return null;
      });
    },

    deleteAll: function () {
      return enqueue(async function () {
        if (!hasCacheApi()) return null;
        await caches.delete(CACHE_NAME);
        return null;
      });
    }
  };

  global.HypaOfflineAudio = api;
})(typeof globalThis !== "undefined" ? globalThis : (typeof window !== "undefined" ? window : self));
