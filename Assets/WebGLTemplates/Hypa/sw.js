/* Hypa Stories WebGL Service Worker (G12: Offline mode)
 *
 * Cache buckets:
 *   - hypa-webgl-build-*: WebGL shell and build artifacts (cleared on build-cache version bump)
 *   - hypa-offline-audio-v1: Downloaded story audio (preserved across WebGL build updates)
 */

const BUILD_CACHE_PREFIX = "hypa-webgl-build-";
const BUILD_CACHE_VERSION = "v5";
const BUILD_CACHE_NAME = BUILD_CACHE_PREFIX + BUILD_CACHE_VERSION;
const AUDIO_CACHE_NAME = "hypa-offline-audio-v1";

const SHELL_PRECACHE_URLS = [
  "./",
  "./index.html",
  "./favicon.png",
  "./firebase-bridge.js?" + BUILD_CACHE_VERSION,
  "./nano-bridge.js?" + BUILD_CACHE_VERSION
];

const EXCLUDED_API_HOSTS = [
  "googleapis.com",
  "firebaseio.com",
  "firebasedatabase.app",
  "accounts.google.com",
  "apis.google.com"
];

function getScopePathPrefix() {
  try {
    const scopeUrl = new URL(self.registration.scope);
    return scopeUrl.pathname.endsWith("/") ? scopeUrl.pathname : scopeUrl.pathname + "/";
  } catch (_) {
    return "/";
  }
}

function getRelativePath(url) {
  const prefix = getScopePathPrefix();
  if (url.pathname.startsWith(prefix)) {
    return url.pathname.slice(prefix.length);
  }
  return url.pathname.replace(/^\/+/, "");
}

function isExcludedApiHost(hostname) {
  const host = (hostname || "").toLowerCase();
  for (let i = 0; i < EXCLUDED_API_HOSTS.length; i++) {
    const suffix = EXCLUDED_API_HOSTS[i];
    if (host === suffix || host.endsWith("." + suffix)) {
      return true;
    }
  }
  return false;
}

function isExcludedRequest(request, url) {
  if (request.method !== "GET") {
    return true;
  }

  if (url.protocol !== "http:" && url.protocol !== "https:") {
    return true;
  }

  if (isExcludedApiHost(url.hostname)) {
    return true;
  }

  // Only intercept same-origin requests; skip external Firebase/API hosts.
  if (url.origin !== self.location.origin) {
    return true;
  }

  const pathname = url.pathname;
  const relPath = getRelativePath(url);

  // Never intercept or cache /hypa/** proxy endpoints or Firebase Hosting reserved routes.
  if (
    pathname === "/hypa" ||
    pathname.startsWith("/hypa/") ||
    relPath === "hypa" ||
    relPath.startsWith("hypa/") ||
    pathname.startsWith("/__/")
  ) {
    return true;
  }

  // Never serve the service worker script itself from cache.
  if (relPath === "sw.js" || pathname === "/sw.js") {
    return true;
  }

  return false;
}

function isNavigationRequest(request, url) {
  if (request.mode === "navigate") {
    return true;
  }
  const relPath = getRelativePath(url);
  return relPath === "" || relPath === "index.html";
}

function isBuildAssetRequest(url) {
  const relPath = getRelativePath(url);
  if (relPath.startsWith("Build/") || relPath.startsWith("StreamingAssets/")) {
    return true;
  }
  if (relPath === "favicon.png" || relPath === "favicon.ico") {
    return true;
  }
  if (relPath.endsWith(".js") && relPath !== "sw.js") {
    return true;
  }
  return false;
}

function isCacheableResponse(response) {
  return Boolean(
    response &&
    response.status === 200 &&
    (response.type === "basic" || response.type === "default")
  );
}

self.addEventListener("install", (event) => {
  event.waitUntil(
    caches.open(BUILD_CACHE_NAME).then((cache) =>
      Promise.allSettled(
        SHELL_PRECACHE_URLS.map((url) =>
          fetch(url, { cache: "no-cache" }).then((response) => {
            if (isCacheableResponse(response)) {
              return normalizeForCache(response).then((clean) => cache.put(url, clean));
            }
          })
        )
      )
    ).then(() => self.skipWaiting())
  );
});

self.addEventListener("activate", (event) => {
  event.waitUntil(
    caches.keys().then((cacheNames) =>
      Promise.all(
        cacheNames
          .filter((name) =>
            name.startsWith(BUILD_CACHE_PREFIX) &&
            name !== BUILD_CACHE_NAME &&
            name !== AUDIO_CACHE_NAME
          )
          .map((name) => caches.delete(name))
      )
    ).then(() => self.clients.claim())
  );
});

async function normalizeForCache(response) {
  if (!response.headers.has("content-encoding")) {
    return response;
  }
  const headers = new Headers(response.headers);
  headers.delete("content-encoding");
  headers.delete("content-length");
  headers.delete("transfer-encoding");
  const body = await response.arrayBuffer();
  return new Response(body, {
    status: response.status,
    statusText: response.statusText,
    headers: headers
  });
}

async function handleNavigation(request) {
  const cache = await caches.open(BUILD_CACHE_NAME);
  try {
    const networkResponse = await fetch(request);
    if (isCacheableResponse(networkResponse)) {
      const toCache = await normalizeForCache(networkResponse.clone());
      await cache.put(request, toCache);
    }
    return networkResponse;
  } catch (err) {
    const cached =
      (await cache.match(request)) ||
      (await cache.match("./index.html")) ||
      (await cache.match("./"));
    if (cached) {
      return cached;
    }
    throw err;
  }
}

async function handleBuildAsset(request) {
  const cache = await caches.open(BUILD_CACHE_NAME);
  const cached = await cache.match(request);
  if (cached) {
    return cached;
  }

  const networkResponse = await fetch(request);
  if (isCacheableResponse(networkResponse)) {
    const toCache = await normalizeForCache(networkResponse.clone());
    await cache.put(request, toCache);
  }
  return networkResponse;
}

self.addEventListener("fetch", (event) => {
  const request = event.request;
  let url;
  try {
    url = new URL(request.url);
  } catch (_) {
    return;
  }

  if (isExcludedRequest(request, url)) {
    return;
  }

  if (isNavigationRequest(request, url)) {
    event.respondWith(handleNavigation(request));
    return;
  }

  if (isBuildAssetRequest(url)) {
    event.respondWith(handleBuildAsset(request));
  }
});
