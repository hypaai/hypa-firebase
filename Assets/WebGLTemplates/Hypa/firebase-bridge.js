// Firebase JS SDK side of the WebGL bridge (G03, docs/web-bridge.md). The Firebase Unity SDK does not run in WebGL, so C#
// calls these through Assets/Plugins/WebGL/HypaFirebase.jslib: call(method, args, ctx) returns a promise; streaming
// methods also send chunks with ctx.emit, and auth and progress changes go out through ctx.event. index.html imports this module and exposes it as window.hypaFirebase.
// Tokens are returned to C# only; nothing here logs a token.
import { initializeApp } from "https://www.gstatic.com/firebasejs/13.4.0/firebase-app.js";
import {
  getAuth, connectAuthEmulator, onAuthStateChanged, signInAnonymously, linkWithPopup, GoogleAuthProvider, OAuthProvider,
} from "https://www.gstatic.com/firebasejs/13.4.0/firebase-auth.js";
import { initializeAppCheck, ReCaptchaEnterpriseProvider, getToken } from "https://www.gstatic.com/firebasejs/13.4.0/firebase-app-check.js";
import {
  initializeFirestore, connectFirestoreEmulator, persistentLocalCache, persistentMultipleTabManager, doc, getDoc, getDocFromCache, setDoc, onSnapshot,
  collection, addDoc,
} from "https://www.gstatic.com/firebasejs/13.4.0/firebase-firestore.js";
import {
  getRemoteConfig, ensureInitialized, fetchAndActivate, getAll,
} from "https://www.gstatic.com/firebasejs/13.4.0/firebase-remote-config.js";
import { getAI, getGenerativeModel, GoogleAIBackend, InferenceMode, InferenceSource } from "https://www.gstatic.com/firebasejs/13.4.0/firebase-ai.js";

/** Thrown to C# as { code, message }. */
class BridgeError extends Error {
  constructor(code, message) { super(message); this.code = code; }
}

// The languages the router may send on device (Remote Config route_on_device_langs). Chrome checks availability per language.
const ON_DEVICE = {
  expectedInputs: [{ type: "text", languages: ["en", "es", "fr"] }],
  expectedOutputs: [{ type: "text", languages: ["en", "es", "fr"] }],
};

let ready = Promise.reject(new BridgeError("not_configured", "Firebase was not initialised."));
ready.catch(() => {});
let auth, appCheck, db, rc, ai, nano, sendEvent = () => {};
let usingEmulators = false;
const cloudModels = new Map();
// Progress: the newest updatedAt this page has seen (set once it has loaded or saved, so the first snapshot is not "news"),
// and a save waiting for sign-in (first launch, still offline).
let known = null, pendingSave = null, unwatch = null;

function init(config, ctx) {
  sendEvent = ctx.event;
  usingEmulators = config.emulators === true;
  const app = initializeApp(config.firebase);
  // The emulators do not check App Check, so it stays off there. The real project on localhost (?firebase=live) uses the
  // App Check debug provider: register the token printed in the console in the Firebase console.
  if (!config.emulators) {
    if (location.hostname === "localhost" || location.hostname === "127.0.0.1") self.FIREBASE_APPCHECK_DEBUG_TOKEN = true;
    if (config.recaptchaEnterpriseSiteKey) {
      appCheck = initializeAppCheck(app, {
        provider: new ReCaptchaEnterpriseProvider(config.recaptchaEnterpriseSiteKey), isTokenAutoRefreshEnabled: true,
      });
    } else {
      console.warn("Hypa: no reCAPTCHA Enterprise site key, so App Check is off and enforced services will refuse calls.");
    }
  }
  auth = getAuth(app);
  // Persistent cache shared by tabs. Where IndexedDB is unavailable (some private windows) Firestore keeps memory only.
  db = initializeFirestore(app, { localCache: persistentLocalCache({ tabManager: persistentMultipleTabManager() }) });
  if (config.emulators) {
    // Ports from firebase.json. Remote Config and AI Logic have no emulator: flags stay on their defaults, cloud Gemini
    // fails, and Gemini Nano works (it runs on the device).
    connectAuthEmulator(auth, "http://" + location.hostname + ":9099", { disableWarnings: true });
    connectFirestoreEmulator(db, location.hostname, 8080);
  }
  rc = getRemoteConfig(app);
  ai = getAI(app, { backend: new GoogleAIBackend() });
  onAuthStateChanged(auth, (user) => {
    sendEvent("uid", user ? user.uid : null);
    watchProgress(user);
    if (user && pendingSave) { const p = pendingSave; pendingSave = null; writeProgress(user, p); }
  });
  // Resolves once the cached user (if any) is restored, so a returning player keeps their anonymous uid.
  ready = auth.authStateReady();
  return ready.then(() => null);
}

async function signIn() {
  await ready;
  if (auth.currentUser) return auth.currentUser.uid;
  return (await signInAnonymously(auth)).user.uid;
}

async function user() {
  await signIn();
  return auth.currentUser;
}

async function link({ provider }) {
  const u = await user();
  const p = provider === "google.com" ? new GoogleAuthProvider() : new OAuthProvider(provider);
  try {
    await linkWithPopup(u, p);
  } catch (e) {
    // Linking must never swap the player for another account and lose this one's progress.
    if (e.code === "auth/credential-already-in-use") throw new BridgeError("already_linked", "That account already belongs to another player.");
    throw e;
  }
  return null;
}

async function appCheckToken() {
  await ready;
  if (usingEmulators) return "";
  if (!appCheck) throw new BridgeError("appcheck", "App Check is not configured.");
  return (await getToken(appCheck, false)).token;
}

const progressRef = (u) => doc(db, "users", u.uid, "progress", "current");

function watchProgress(u) {
  if (unwatch) { unwatch(); unwatch = null; }
  if (!u) return;
  unwatch = onSnapshot(progressRef(u), (snap) => {
    // News only from the server, about a save newer than anything this page has loaded or saved. Our own saves come back
    // with pending writes; the cache replays what we already had.
    if (known === null || snap.metadata.hasPendingWrites || snap.metadata.fromCache || !snap.exists()) return;
    const p = snap.data();
    if (!(p.updatedAt > known)) return;
    known = p.updatedAt;
    sendEvent("progress", p);
  }, (e) => console.warn("Hypa: progress listener stopped (" + e.code + ")."));
}

async function loadProgress() {
  let u;
  try { u = await user(); } catch { return pendingSave; } // first launch offline: nothing on the server is reachable yet
  let snap;
  try { snap = await getDoc(progressRef(u)); } catch { snap = await getDocFromCache(progressRef(u)).catch(() => null); }
  const p = snap && snap.exists() ? snap.data() : null;
  see(p ? p.updatedAt : 0);
  return p;
}

function writeProgress(u, p) {
  // setDoc resolves only when the server confirms, which never happens offline. The write is in the local cache as soon as
  // setDoc is called, which is all SaveAsync promises; errors (rules, quota) are logged without the data.
  setDoc(progressRef(u), p).catch((e) => console.warn("Hypa: progress not saved (" + e.code + ")."));
}

function see(updatedAt) {
  if (known === null || updatedAt > known) known = updatedAt;
}

async function saveProgress(p) {
  see(p.updatedAt);
  await ready;
  if (auth.currentUser) { writeProgress(auth.currentUser, p); return null; }
  // Not signed in yet (first launch, maybe offline): keep the newest save and write it once sign-in succeeds.
  pendingSave = p;
  signInAnonymously(auth).catch(() => {});
  return null;
}

const profileRef = (u) => doc(db, "users", u.uid);

async function loadProfile() {
  let u;
  try { u = await user(); } catch { return null; }
  let snap;
  try { snap = await getDoc(profileRef(u)); } catch { snap = await getDocFromCache(profileRef(u)).catch(() => null); }
  return snap && snap.exists() ? snap.data() : null;
}

async function saveProfile(p) {
  const u = await user();
  setDoc(profileRef(u), p).catch((e) => console.warn("Hypa: profile not saved (" + e.code + ")."));
  return null;
}

async function fetchFlags() {
  if (usingEmulators) return {};
  await ready;
  await ensureInitialized(rc);
  await fetchAndActivate(rc).catch(() => {}); // offline: the last activated values stay
  const values = {};
  for (const [key, value] of Object.entries(getAll(rc))) {
    if (value.getSource() === "remote") values[key] = value.asString();
  }
  return values;
}

function cloudModel(name) {
  requireCloudProject();
  if (!cloudModels.has(name)) cloudModels.set(name, getGenerativeModel(ai, { model: name }));
  return cloudModels.get(name);
}

function requireCloudProject() {
  if (usingEmulators) throw new BridgeError("not_configured", "Cloud Gemini is unavailable in the Firebase emulators.");
}

async function nanoStatus() {
  // Safari, Firefox and phones have no Prompt API: the router uses the cloud.
  if (!("LanguageModel" in self)) return "unavailable";
  return self.LanguageModel.availability(ON_DEVICE);
}

async function nanoModel() {
  await ready;
  // ONLY_ON_DEVICE, never PREFER: an answer from this model is always from the device, so the route chip is honest, and
  // G05's router does the cloud fallback itself.
  return nano || (nano = getGenerativeModel(ai, { mode: InferenceMode.ONLY_ON_DEVICE, onDeviceParams: { createOptions: ON_DEVICE } }));
}

async function readyNano() {
  // ONLY_ON_DEVICE would wait for a download that can take minutes. Refuse instead, so a story never waits on it.
  const status = await nanoStatus();
  if (status !== "available") throw new BridgeError("unavailable", "On-device model is " + status + ".");
  return nanoModel();
}

function checkOnDevice(response) {
  if (response.inferenceSource !== InferenceSource.ON_DEVICE) throw new BridgeError("not_on_device", "The answer did not come from the device.");
}

const NANO_FIRST_CHUNK_MS = 6000;

function withTimeoutSignal(parentSignal, ms) {
  const ctrl = new AbortController();
  let timedOut = false;
  const onParent = () => ctrl.abort(parentSignal.reason);
  if (parentSignal) {
    if (parentSignal.aborted) ctrl.abort(parentSignal.reason);
    else parentSignal.addEventListener("abort", onParent, { once: true });
  }
  const timer = setTimeout(() => {
    timedOut = true;
    ctrl.abort(new BridgeError("timeout", "On-device model timed out."));
  }, ms);
  return {
    signal: ctrl.signal,
    didTimeout: () => timedOut,
    clear: () => clearTimeout(timer),
    dispose: () => {
      clearTimeout(timer);
      if (parentSignal) parentSignal.removeEventListener("abort", onParent);
    },
  };
}

async function generateNativeNano(prompt, parentSignal) {
  const status = await nanoStatus();
  if (status !== "available") throw new BridgeError("unavailable", "On-device model is " + status + ".");
  const gate = withTimeoutSignal(parentSignal, NANO_FIRST_CHUNK_MS);
  let session = null;
  try {
    session = await self.LanguageModel.create({ ...ON_DEVICE, signal: gate.signal });
    const text = await session.prompt(prompt, { signal: gate.signal });
    gate.clear();
    return text || "";
  } catch (e) {
    if (gate.didTimeout()) throw new BridgeError("timeout", "On-device model timed out.");
    console.warn("Hypa: on-device Nano generate failed:", e?.name || e?.code || e);
    throw e instanceof BridgeError ? e : new BridgeError(e?.code || e?.name || "nano_error", String(e?.message || e));
  } finally {
    gate.dispose();
    if (session && typeof session.destroy === "function") {
      try { session.destroy(); } catch {}
    }
  }
}

async function streamNativeNano(prompt, emit, parentSignal) {
  const status = await nanoStatus();
  if (status !== "available") throw new BridgeError("unavailable", "On-device model is " + status + ".");
  const gate = withTimeoutSignal(parentSignal, NANO_FIRST_CHUNK_MS);
  let session = null;
  let emitted = 0;
  try {
    session = await self.LanguageModel.create({ ...ON_DEVICE, signal: gate.signal });
    const iterable = session.promptStreaming(prompt, { signal: gate.signal });
    for await (const chunk of iterable) {
      if (gate.signal.aborted) break;
      const text = typeof chunk === "string" ? chunk : "";
      if (text) {
        if (emitted === 0) gate.clear();
        emitted++;
        emit(text);
      }
    }
    if (gate.didTimeout() && emitted === 0) throw new BridgeError("timeout", "On-device model timed out.");
    if (emitted === 0) throw new BridgeError("empty", "On-device model returned an empty answer.");
    return null;
  } catch (e) {
    if (gate.didTimeout()) throw new BridgeError("timeout", "On-device model timed out.");
    console.warn("Hypa: on-device Nano stream failed:", e?.name || e?.code || e);
    throw e instanceof BridgeError ? e : new BridgeError(e?.code || e?.name || "nano_error", String(e?.message || e));
  } finally {
    gate.dispose();
    if (session && typeof session.destroy === "function") {
      try { session.destroy(); } catch {}
    }
  }
}

async function generate({ side, model, prompt }, { signal }) {
  if (side === "device") return generateNativeNano(prompt, signal);
  const m = cloudModel(model);
  const result = await m.generateContent(prompt, { signal });
  return result.response.text();
}

async function stream({ side, model, prompt }, { emit, signal }) {
  if (side === "device") return streamNativeNano(prompt, emit, signal);
  const m = cloudModel(model);
  const result = await m.generateContentStream(prompt, { signal });
  for await (const chunk of result.stream) {
    if (signal.aborted) break;
    const text = chunk.text();
    if (text) emit(text);
  }
  return null;
}

async function generateTurn({ model, contents, tools }, { signal }) {
  requireCloudProject();
  const params = { model };
  if (tools && tools.length) params.tools = [{ functionDeclarations: tools }];
  const response = (await getGenerativeModel(ai, params).generateContent({ contents }, { signal })).response;
  const calls = (response.functionCalls && response.functionCalls()) || [];
  const content = (response.candidates && response.candidates[0] && response.candidates[0].content) || { role: "model", parts: [] };
  return { content, calls, text: calls.length ? "" : response.text() };
}

async function logRoute(event) {
  const u = await user();
  addDoc(collection(db, "routes", u.uid, "events"), event).catch((e) => console.warn("Hypa: route event not saved (" + e.code + ")."));
  return null;
}

async function nanoDownload(args, { emit }) {
  // Needs a recent user gesture (Chrome's rule for starting a download); C# calls it from a button press.
  await (await nanoModel()).initializeDeviceModel((fraction) => emit(fraction));
  return nanoStatus();
}

const methods = {
  init, signIn, link, idToken: async () => (await user()).getIdToken(), appCheckToken,
  loadProgress, saveProgress, loadProfile, saveProfile, fetchFlags, generate, stream, generateTurn, logRoute, nanoStatus, nanoDownload,
};

/** Runs a method. ctx: { emit(chunk), event(name, value), signal }. */
export function call(method, args, ctx) {
  const fn = methods[method];
  if (!fn) return Promise.reject(new BridgeError("bad_request", "Unknown method " + method + "."));
  return Promise.resolve().then(() => fn(args, ctx));
}
