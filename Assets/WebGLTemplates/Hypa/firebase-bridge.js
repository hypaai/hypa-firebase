// Firebase JS SDK side of the WebGL bridge (G03, docs/web-bridge.md). The Firebase Unity SDK does not run in WebGL, so C#
// calls these through Assets/Plugins/WebGL/HypaFirebase.jslib: call(method, args, ctx) returns a promise; streaming
// methods also send chunks with ctx.emit, and auth and progress changes go out through ctx.event. index.html imports this module and exposes it as window.hypaFirebase.
// Tokens are returned to C# only; nothing here logs a token.
import { initializeApp } from "https://www.gstatic.com/firebasejs/13.4.0/firebase-app.js";
import {
  getAuth, connectAuthEmulator, onAuthStateChanged, signInAnonymously, signOut, linkWithPopup, signInWithCredential, GoogleAuthProvider, OAuthProvider,
} from "https://www.gstatic.com/firebasejs/13.4.0/firebase-auth.js";
import { initializeAppCheck, ReCaptchaEnterpriseProvider, getToken } from "https://www.gstatic.com/firebasejs/13.4.0/firebase-app-check.js";
import {
  initializeFirestore, connectFirestoreEmulator, persistentLocalCache, persistentMultipleTabManager, doc, getDoc, getDocFromCache, setDoc, runTransaction, onSnapshot,
  collection, addDoc, getDocs,
} from "https://www.gstatic.com/firebasejs/13.4.0/firebase-firestore.js";
import {
  getRemoteConfig, ensureInitialized, fetchAndActivate, getAll,
} from "https://www.gstatic.com/firebasejs/13.4.0/firebase-remote-config.js";
import {
  getDatabase, connectDatabaseEmulator, ref, get, set, remove, onValue, onDisconnect, serverTimestamp,
} from "https://www.gstatic.com/firebasejs/13.4.0/firebase-database.js";
import {
  getAI, getGenerativeModel, getLiveGenerativeModel, GoogleAIBackend, InferenceMode, InferenceSource, ResponseModality,
} from "https://www.gstatic.com/firebasejs/13.4.0/firebase-ai.js";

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
let auth, appCheck, db, rc, ai, nano, rtdb = null, sendEvent = () => {};
let usingEmulators = false;
let firebaseConfig = null, appCheckSiteKey = null; // kept for the circle identity's own app (roomIdentity)
const cloudModels = new Map();
// Progress: the newest updatedAt this page has seen (set once it has loaded or saved, so the first snapshot is not "news"),
// and a save waiting for sign-in (first launch, still offline).
let known = null, pendingSave = null, unwatch = null;

function init(config, ctx) {
  sendEvent = ctx.event;
  usingEmulators = config.emulators === true;
  // Google sign-in (Sign in to sync) needs an auth domain; the emulators serve its popup themselves, so any name will do.
  if (usingEmulators && !config.firebase.authDomain) config.firebase.authDomain = config.firebase.projectId + ".firebaseapp.com";
  firebaseConfig = config.firebase;
  // The shared App Check debug token: from the local config (tools/appcheck-debug.py), or handed to the page by
  // tools/live-web.mjs from APPCHECK_DEBUG_TOKEN in .env.local. Only ever used on a local page.
  const debugToken = config.appCheckDebugToken || self.HYPA_APPCHECK_DEBUG_TOKEN || "";
  // the circle identity's app needs App Check too; on a local page the debug token stands in for a missing site key
  appCheckSiteKey = config.recaptchaEnterpriseSiteKey || (!config.emulators && isLocalPage() && debugToken ? "debug-token-only" : null);
  if (config.roomTimeoutMs > 0) tokenMs = writeMs = config.roomTimeoutMs; // tests only
  if (config.roomHandoverWaitMs >= 0) handoverWaitMs = config.roomHandoverWaitMs; // tests only
  const app = initializeApp(config.firebase);
  // The emulators do not check App Check, so it stays off there. The real project from a local page uses the App Check debug
  // provider: the shared token from tools/appcheck-debug.py if the local config has one (registered for every platform), else a
  // token the SDK prints in the console for you to register. Never on a public page.
  if (!config.emulators) {
    const local = isLocalPage();
    if (local) self.FIREBASE_APPCHECK_DEBUG_TOKEN = debugToken || true;
    // With a debug token the SDK never asks reCAPTCHA, so a local page needs no site key: a missing one must not switch
    // App Check off there (the live services would then refuse every call).
    const siteKey = config.recaptchaEnterpriseSiteKey || (local && debugToken ? "debug-token-only" : "");
    if (siteKey) {
      appCheck = initializeAppCheck(app, {
        provider: new ReCaptchaEnterpriseProvider(siteKey), isTokenAutoRefreshEnabled: true,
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
  // Story Circle rooms (G09): only when the config names a Realtime Database.
  if (config.firebase.databaseURL) {
    rtdb = getDatabase(app);
    if (config.emulators) connectDatabaseEmulator(rtdb, location.hostname, 9000);
    onValue(ref(rtdb, ".info/serverTimeOffset"), (s) => sendEvent("roomOffset", s.val() || 0));
    onValue(ref(rtdb, ".info/connected"), (s) => {
      if (s.val() !== true) return;
      flushStories(); // a story result queued offline merges with the server copy once the connection is back
      if (room && room.db === rtdb) rejoinPresence();
    });
  }
  rc = getRemoteConfig(app);
  ai = getAI(app, { backend: new GoogleAIBackend() });
  let accountUid;
  onAuthStateChanged(auth, (user) => {
    const next = user ? user.uid : null;
    const previous = accountUid;
    accountUid = next;
    sendEvent("uid", next);
    watchProgress(user);
    if (user) ready.then(() => flushStories()).catch(() => {});
    // A save made before the first sign-in belongs to that first account. A later switch must not copy it onto Google.
    if (!pendingSave) return;
    if (user && (previous == null || previous === next)) { const p = pendingSave; pendingSave = null; writeProgress(user, p); }
    else if (previous && next !== previous) pendingSave = null;
  });
  if (typeof self.addEventListener === "function") self.addEventListener("online", () => flushStories());
  // Resolves once the cached user (if any) is restored, so a returning player keeps their anonymous uid.
  ready = auth.authStateReady();
  // A score saved offline in an earlier visit merges now that the page is open. Not awaited: offline, a transaction can
  // take a long time to give up, and sign-in (so the whole game's Firebase start) must not wait for it.
  return ready.then(() => { flushStories().catch(() => {}); return null; });
}

/** This machine or the local network (HypaConfig.IsLocalHost): the only pages that may use an App Check debug token. */
function isLocalPage() {
  const h = location.hostname;
  if (h === "localhost" || h === "127.0.0.1" || h === "[::1]" || h.endsWith(".local")) return true;
  const m = /^(\d+)\.(\d+)\.\d+\.\d+$/.exec(h);
  if (!m) return false;
  const a = +m[1], b = +m[2];
  return a === 127 || a === 10 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168);
}

async function signIn() {
  await ready;
  const u = auth.currentUser;
  if (u) {
    // The browser keeps the last sign-in. After the emulators restart without their data that user is gone, the token never
    // refreshes, and the Realtime Database never connects: room writes wait forever. On the emulators, start a fresh session.
    if (!usingEmulators) return u.uid;
    try {
      await u.getIdToken();
      return u.uid;
    } catch (e) {
      console.warn("Hypa: the saved emulator sign-in is no longer valid (" + (e.code || e.name) + "); signing in again.");
      await signOut(auth);
    }
  }
  return (await signInAnonymously(auth)).user.uid;
}

async function user() {
  await signIn();
  return auth.currentUser;
}

// Sign in to sync (G08): links this device's anonymous account to Google or Apple, so its progress stays. When that account
// already has a player (signed in on another device first), this device switches to it, so both share one save; what this
// anonymous account saved stays on this device only. Returns "linked" or "switched".
async function link({ provider }) {
  const u = await user();
  const p = provider === "google.com" ? new GoogleAuthProvider() : new OAuthProvider(provider);
  try {
    await linkWithPopup(u, p);
    return "linked";
  } catch (e) {
    if (e.code !== "auth/credential-already-in-use") throw e;
    const credential = provider === "google.com" ? GoogleAuthProvider.credentialFromError(e) : OAuthProvider.credentialFromError(e);
    if (!credential) throw e;
    await signInWithCredential(auth, credential);
    return "switched";
  }
}

/** Who is signed in: { anonymous, email }, or null before sign-in. */
async function account() {
  await ready;
  const u = auth.currentUser;
  return u ? { anonymous: u.isAnonymous, email: u.email || "" } : null;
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
  const at = auth.currentUser ? auth.currentUser.uid : null;
  await ready;
  const u = auth.currentUser;
  // The account changed while this save was waiting: it belongs to the previous one, so it is not written.
  if (at !== null && (!u || u.uid !== at)) return null;
  if (u) { writeProgress(u, p); return null; }
  // Not signed in yet (first launch, maybe offline): keep the newest save and write it once the first sign-in succeeds.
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
  // Sign in to sync can switch accounts while this write was waiting. The character it carries belongs to the previous
  // account, so it must not replace the one now signed in.
  if (!auth.currentUser || auth.currentUser.uid !== u.uid) return null;
  setDoc(profileRef(u), p).catch((e) => console.warn("Hypa: profile not saved (" + e.code + ")."));
  return null;
}

async function fetchFlags() {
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
  if (!cloudModels.has(name)) cloudModels.set(name, getGenerativeModel(ai, { model: name }));
  return cloudModels.get(name);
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

async function generate({ side, model, prompt }, { signal }) {
  const m = side === "device" ? await readyNano() : cloudModel(model);
  const result = await m.generateContent(prompt, { signal });
  if (side === "device") checkOnDevice(result.response);
  return result.response.text();
}

async function stream({ side, model, prompt }, { emit, signal }) {
  const m = side === "device" ? await readyNano() : cloudModel(model);
  const result = await m.generateContentStream(prompt, { signal });
  for await (const chunk of result.stream) {
    if (signal.aborted) break;
    if (side === "device") checkOnDevice(chunk);
    const text = chunk.text();
    if (text) emit(text);
  }
  return null;
}

async function generateTurn({ model, contents, tools }, { signal }) {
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

// ---------- Live API (G10): talking with the old woman ----------
// One session at a time. The page records the microphone (echo cancellation on, so she does not hear herself) and plays her
// voice, so audio never crosses into C#; transcripts, tool calls, interruptions and levels go back as liveStart's chunks.
// No voice activity settings: the SDK's defaults. The session ends when C# aborts the call (End, leaving the hut).

const LIVE_WORKLET =
  "class Live16k extends AudioWorkletProcessor {" +
  " constructor() { super(); this.step = sampleRate / 16000; this.acc = 0; this.sum = 0; this.n = 0; this.sq = 0; this.buf = new Int16Array(1600); this.len = 0; }" +
  " process(inputs) { var ch = inputs[0] && inputs[0][0]; if (!ch) return true;" +
  "  for (var i = 0; i < ch.length; i++) { this.sum += ch[i]; this.n++; this.acc += 1;" +
  "   if (this.acc >= this.step) { this.acc -= this.step; var v = this.sum / this.n; this.sum = 0; this.n = 0; this.sq += v * v;" +
  "    this.buf[this.len++] = Math.max(-32768, Math.min(32767, Math.round(v * 32767)));" +
  "    if (this.len === this.buf.length) { this.port.postMessage({ pcm: this.buf.slice(0), rms: Math.sqrt(this.sq / this.len) }); this.len = 0; this.sq = 0; } } }" +
  "  return true; } }" +
  " registerProcessor('hypa-live-16k', Live16k);";
const LIVE_SPEECH_RMS = 0.02; // the same speech threshold as MicListener, for the first-audio timing only
let live = null;

function base64(buffer) {
  const bytes = new Uint8Array(buffer);
  let s = "";
  for (let i = 0; i < bytes.length; i += 0x8000) s += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
  return btoa(s);
}

class LiveRun {
  constructor(session, emit) {
    this.session = session; this.emit = emit;
    this.stopped = false; this.held = false;
    this.sources = []; this.next = 0; this.lastSpeech = 0; this.spoke = false; this.mic = 0; this.sent = { v: -1, mic: -1 };
  }

  async start() {
    this.ctx = new AudioContext();
    if (this.ctx.state === "suspended") await this.ctx.resume().catch(() => {});
    this.out = this.ctx.createGain();
    this.analyser = this.ctx.createAnalyser();
    this.analyser.fftSize = 512;
    this.out.connect(this.analyser);
    this.analyser.connect(this.ctx.destination);
    this.levels = setInterval(() => this.level(), 66);
    try {
      this.stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true, channelCount: 1 } });
    } catch (e) {
      this.emit({ t: "mic", state: "denied" }); // the conversation carries on in text
      return;
    }
    if (this.stopped) { this.stream.getTracks().forEach((t) => t.stop()); return; }
    const url = URL.createObjectURL(new Blob([LIVE_WORKLET], { type: "application/javascript" }));
    await this.ctx.audioWorklet.addModule(url);
    URL.revokeObjectURL(url);
    if (this.stopped) return;
    this.node = new AudioWorkletNode(this.ctx, "hypa-live-16k");
    this.node.port.onmessage = (e) => this.heard(e.data);
    this.ctx.createMediaStreamSource(this.stream).connect(this.node);
    this.emit({ t: "mic", state: "on" });
  }

  heard({ pcm, rms }) {
    this.mic = Math.min(1, rms * 6);
    if (rms > LIVE_SPEECH_RMS) this.lastSpeech = performance.now();
    if (this.held || this.stopped) return;
    this.session.sendAudioRealtime({ mimeType: "audio/pcm;rate=16000", data: base64(pcm.buffer) }).catch(() => {});
  }

  play(data) {
    const bytes = Uint8Array.from(atob(data), (c) => c.charCodeAt(0));
    const pcm = new Int16Array(bytes.buffer, 0, bytes.length >> 1);
    const buffer = this.ctx.createBuffer(1, pcm.length, 24000);
    const ch = buffer.getChannelData(0);
    for (let i = 0; i < pcm.length; i++) ch[i] = pcm[i] / 32768;
    const src = this.ctx.createBufferSource();
    src.buffer = buffer;
    src.connect(this.out);
    src.onended = () => { this.sources = this.sources.filter((x) => x !== src); };
    this.next = Math.max(this.ctx.currentTime, this.next);
    src.start(this.next);
    this.next += buffer.duration;
    this.sources.push(src);
  }

  interrupt() {
    this.sources.forEach((s) => { try { s.stop(0); } catch (e) { /* already ended */ } });
    this.sources = [];
    if (this.ctx) this.next = this.ctx.currentTime;
  }

  level() {
    if (!this.analyser) return;
    const buf = new Float32Array(this.analyser.fftSize);
    this.analyser.getFloatTimeDomainData(buf);
    let sum = 0;
    for (let i = 0; i < buf.length; i++) sum += buf[i] * buf[i];
    const v = Math.round(Math.min(1, Math.sqrt(sum / buf.length) * 5) * 50) / 50, mic = Math.round(this.mic * 50) / 50;
    if (v === this.sent.v && mic === this.sent.mic) return;
    this.sent = { v, mic };
    this.emit({ t: "level", v, mic });
  }

  async loop() {
    for await (const m of this.session.receive()) {
      if (this.stopped) break;
      if (m.type === "serverContent") {
        if (m.interrupted) { this.interrupt(); this.spoke = false; this.emit({ t: "interrupted" }); }
        if (m.inputTranscription && m.inputTranscription.text) this.emit({ t: "in", text: m.inputTranscription.text });
        for (const part of (m.modelTurn && m.modelTurn.parts) || []) {
          const inline = part.inlineData;
          if (!inline || !inline.mimeType || !inline.mimeType.startsWith("audio/") || this.held) continue;
          if (!this.spoke) {
            this.spoke = true;
            const since = performance.now() - this.lastSpeech;
            this.emit({ t: "first", ms: this.lastSpeech > 0 && since < 15000 ? Math.round(since) : 0 });
          }
          this.play(inline.data);
        }
        if (m.outputTranscription && m.outputTranscription.text) this.emit({ t: "out", text: m.outputTranscription.text });
        if (m.turnComplete) { this.spoke = false; this.emit({ t: "turn" }); }
      } else if (m.type === "toolCall") {
        this.emit({ t: "tool", calls: (m.functionCalls || []).map((c) => ({ id: c.id, name: c.name, args: c.args || {} })) });
      } else if (m.type === "toolCallCancellation") {
        this.emit({ t: "toolCancel", ids: m.ids || [] });
      } else if (m.type === "goingAwayNotice") {
        this.emit({ t: "goAway", timeLeft: m.timeLeft || 0 });
      } else if (m.type === "sessionResumptionUpdate") {
        if (m.newHandle && m.resumable !== false) this.emit({ t: "handle", handle: m.newHandle });
      }
    }
  }

  stop() {
    if (this.stopped) return;
    this.stopped = true;
    clearInterval(this.levels);
    this.interrupt();
    if (this.node) { this.node.port.onmessage = null; this.node.disconnect(); }
    if (this.stream) this.stream.getTracks().forEach((t) => t.stop());
    if (this.ctx && this.ctx.state !== "closed") this.ctx.close().catch(() => {});
    this.session.close().catch(() => {});
    if (live === this) live = null;
  }
}

async function liveConnect({ model, system, voice, handle, tools }) {
  const generationConfig = {
    responseModalities: [ResponseModality.AUDIO],
    inputAudioTranscription: {}, outputAudioTranscription: {},
    contextWindowCompression: { slidingWindow: {} },
  };
  if (voice) generationConfig.speechConfig = { voiceConfig: { prebuiltVoiceConfig: { voiceName: voice } } };
  const params = { model, generationConfig };
  if (system) params.systemInstruction = system;
  if (tools && tools.length) params.tools = [{ functionDeclarations: tools }];
  return getLiveGenerativeModel(ai, params).connect(handle ? { handle } : {});
}

const LIVE_FALLBACK_VOICE = "Aoede";

async function liveStart(args, { emit, signal }) {
  await ready;
  if (live) live.stop();
  let session;
  try {
    session = await liveConnect(args);
  } catch (e) {
    // the model's default voice is a man's (Puck): fall back to another woman's voice, never to the default
    if (!args.voice || args.voice === LIVE_FALLBACK_VOICE) throw e;
    console.warn("Hypa: Live session refused with voice " + args.voice + "; trying " + LIVE_FALLBACK_VOICE + ".");
    session = await liveConnect({ ...args, voice: LIVE_FALLBACK_VOICE });
  }
  const run = (live = new LiveRun(session, emit));
  signal.addEventListener("abort", () => run.stop(), { once: true });
  if (signal.aborted) { run.stop(); return null; }
  emit({ t: "ready" });
  try {
    await run.start();
  } catch (e) {
    console.warn("Hypa: the microphone could not start for the Live session (" + (e && e.name) + ").");
    emit({ t: "mic", state: "denied" });
  }
  try { await run.loop(); } finally { run.stop(); }
  return null;
}

async function liveSend({ text }) {
  if (live) await live.session.sendTextRealtime(text);
  return null;
}

async function liveTool({ id, name, result }) {
  if (live) await live.session.sendFunctionResponses([{ id, name, response: { result } }]);
  return null;
}

async function liveHold({ on }) {
  if (live) { live.held = !!on; if (on) live.interrupt(); }
  return null;
}

// ---------- Story Circle rooms (G09, docs/contracts.md section 4) ----------
// The room node is not readable as a whole, so each child is listened to on its own. Presence: onDisconnect sets
// players/{uid}/online to false (never removes anything, so handover still works) and is set again on every reconnect.
// Handover and turn-taking are decided in C# (RoomHandover, CircleSession); this side only reads and writes.
//
// Who the room sees (roomIdentity): the signed-in user, when their ID token can be fetched and the database accepts it. When it
// can't (no sign-in at all, an expired or revoked session, a deleted or disabled account, a token that never comes or that the
// database refuses), the circle must still be made, so the room falls back to a circle identity: an anonymous user of a second
// Firebase app, one per account ("hypa-circle-{account uid}", or "hypa-circle" with no sign-in), kept by this browser so it
// comes back the same each time. The player's own sign-in, progress and profile are never touched.
// Tracing it back: the circle identity writes circleLinks/{its uid} = { account, accountType, reason, platform, at }, which only
// the server can read, and create and join return the identity to C# (IRoomSync.Identity).

let room = null; // { code, uid, db, me, unsubs, answersSeen, primed }
const circles = new Map(); // app name -> { auth, db }
let tokenMs = 10000, writeMs = 12000, handoverWaitMs = 5000;
const ROOM_ALPHABET = "BCDFGHJKLMNPQRSTVWXZ"; // RoomCode.Alphabet

function database() {
  if (!rtdb) throw new BridgeError("not_configured", "No Realtime Database URL in the web config.");
  return rtdb;
}

const roomRef = (path) => ref(room.db, "rooms/" + room.code + (path ? "/" + path : ""));
const denied = (e) => e && (e.code === "PERMISSION_DENIED" || String(e.message || "").toLowerCase().includes("permission"));
const why = (e) => (e && (e.code || e.name)) || "unknown";
const timedOut = (e) => e instanceof BridgeError && e.code === "timeout";

/** Rejects with a "timeout" BridgeError after ms. Realtime Database writes with a token it can't use wait forever otherwise. */
function withTimeout(promise, ms, what) {
  let timer;
  const late = new Promise((_, reject) => { timer = setTimeout(() => reject(new BridgeError("timeout", what + " took too long.")), ms); });
  return Promise.race([promise, late]).finally(() => clearTimeout(timer));
}

function newRoomCode() {
  const out = [];
  const byte = new Uint8Array(1);
  while (out.length < 5) {
    crypto.getRandomValues(byte);
    if (byte[0] < 240) out.push(ROOM_ALPHABET[byte[0] % ROOM_ALPHABET.length]); // 240 = 12 x 20: every letter equally likely
  }
  return out.join("");
}

/** The circle app for an account (or for "no sign-in"), made the first time it is needed. */
function circleApp(account) {
  const name = "hypa-circle" + (account ? "-" + account : "");
  if (circles.has(name)) return circles.get(name);
  database();
  const app = initializeApp(firebaseConfig, name);
  if (!usingEmulators && appCheckSiteKey) {
    initializeAppCheck(app, { provider: new ReCaptchaEnterpriseProvider(appCheckSiteKey), isTokenAutoRefreshEnabled: true });
  }
  const a = getAuth(app);
  const d = getDatabase(app);
  if (usingEmulators) {
    connectAuthEmulator(a, "http://" + location.hostname + ":9099", { disableWarnings: true });
    connectDatabaseEmulator(d, location.hostname, 9000);
  }
  onValue(ref(d, ".info/connected"), (s) => { if (s.val() === true && room && room.db === d) rejoinPresence(); });
  const c = { name, auth: a, db: d };
  circles.set(name, c);
  return c;
}

const accountTypeOf = (u) => (u.isAnonymous ? "anonymous" : "linked");

/** The signed-in user as far as can be told: { own } if their token works, else what the fallback should record. */
async function mainIdentity() {
  const db = database();
  let u = null;
  try { u = await withTimeout(user(), tokenMs, "Signing in"); }
  catch (e) {
    u = auth && auth.currentUser; // a session that exists but could not be confirmed
    console.warn("Hypa: sign-in for the circle failed (" + why(e) + ").");
    if (!u) return { own: null, account: null, accountType: "none", reason: "no_sign_in" };
  }
  const account = u.uid, accountType = accountTypeOf(u);
  try {
    await withTimeout(u.getIdToken(), tokenMs, "Fetching the sign-in token");
    return { own: { uid: u.uid, db, fallback: false, account, accountType, reason: null }, account, accountType };
  } catch (e) {
    console.warn("Hypa: the signed-in user's token can't be used for the circle (" + why(e) + ").");
    return { own: null, account, accountType, reason: timedOut(e) ? "token_timeout" : "token_failed" };
  }
}

/** The account's circle identity, signed in again if its saved session is gone. */
async function circleIdentity(account, accountType, reason) {
  const c = circleApp(account);
  await c.auth.authStateReady();
  let u = c.auth.currentUser;
  if (u) {
    try { await withTimeout(u.getIdToken(), tokenMs, "Fetching the circle token"); }
    catch (e) { console.warn("Hypa: the saved circle sign-in is no longer valid (" + why(e) + "); signing in again."); await signOut(c.auth).catch(() => {}); u = null; }
  }
  if (!u) u = (await withTimeout(signInAnonymously(c.auth), tokenMs, "Signing in to the circle")).user;
  return { uid: u.uid, db: c.db, fallback: true, account: account || null, accountType: account ? accountType : "none", reason };
}

/** circleLinks/{circle uid}: who this circle identity stands for, for the server. Never blocks the circle. */
async function recordLink(id, platform) {
  const link = { accountType: id.accountType, reason: id.reason, platform: platform || "web", at: serverTimestamp() };
  if (id.account) link.account = id.account;
  try { await withTimeout(set(ref(id.db, "circleLinks/" + id.uid), link), writeMs, "Recording the circle link"); }
  catch (e) { console.warn("Hypa: the circle link was not recorded (" + why(e) + ")."); }
}

/** What C# gets back (IRoomSync.Identity): uids and why, never a token. */
const identityOut = (id) => ({ uid: id.uid, account: id.account, accountType: id.accountType, fallback: id.fallback, reason: id.reason });

/**
 * Runs a room step as the signed-in user; if their token can't be used, or the database refuses them or never answers, runs
 * it again as the account's circle identity. step(id, retry) gets the identity and whether this is the second try.
 */
async function roomIdentity(step, platform) {
  const main = await mainIdentity();
  let reason = main.reason;
  if (main.own) {
    try { return await step(main.own, false); }
    catch (e) {
      if (!(e instanceof BridgeError) || (e.code !== "denied" && e.code !== "timeout")) throw e;
      reason = e.code === "denied" ? "refused" : "write_timeout";
      console.warn("Hypa: the circle did not accept the signed-in user (" + e.code + ").");
    }
  }
  const id = await circleIdentity(main.account, main.accountType, reason);
  console.warn("Hypa: the circle uses its own identity " + id.uid + " for " + (id.account || "no account") + " (" + id.accountType + ", " + reason + ").");
  await recordLink(id, platform);
  return step(id, main.own !== null);
}

function playerEntry(me) {
  return { name: String(me.name || "").slice(0, 24), platform: me.platform || "web", seat: me.seat, online: true, handUp: !!me.handUp };
}

async function seat(me) {
  await set(roomRef("players/" + room.uid), playerEntry(me));
  await onDisconnect(roomRef("players/" + room.uid + "/online")).set(false);
}

function rejoinPresence() {
  // after a dropped connection the server ran onDisconnect (online = false): say we are back, and arm it again
  if (!room) return;
  seat(room.me).catch((e) => console.warn("Hypa: room presence not restored (" + (e.code || e.name) + ")."));
}

function listen() {
  const on = (path, fn) => room.unsubs.push(onValue(roomRef(path), (s) => fn(s.val()), (e) => {
    console.warn("Hypa: room listener stopped (" + (e.code || e.name) + ").");
    if (denied(e)) closeRoom();
  }));
  on("host", (v) => { if (v === null) closeRoom(); else sendEvent("roomHost", v); });
  on("state", (v) => { if (v !== null) sendEvent("roomState", v); });
  on("storyId", (v) => { if (v !== null) sendEvent("roomStory", v); });
  on("language", (v) => { if (v !== null) sendEvent("roomLanguage", v); });
  on("clock", (v) => { if (v !== null) sendEvent("roomClock", v); });
  on("players", (v) => sendEvent("roomPlayers", v || {}));
  on("poses", (v) => sendEvent("roomPoses", v || {}));
  on("game", (v) => { if (v !== null) sendEvent("roomGame", v); });
  on("answers", (v) => {
    const all = v || {};
    const keys = Object.keys(all).map(Number).filter((n) => Number.isInteger(n) && n >= 0).sort((a, b) => a - b);
    if (!room.primed) { room.primed = true; room.answersSeen = keys.length ? keys[keys.length - 1] : -1; room.nextAnswer = room.answersSeen + 1; return; }
    for (const n of keys) {
      if (n <= room.answersSeen) continue;
      room.answersSeen = n;
      room.nextAnswer = Math.max(room.nextAnswer, n + 1);
      if (all[n] && all[n].uid !== room.uid) sendEvent("roomAnswer", all[n]);
    }
  });
}

function stopListening() {
  if (!room) return;
  for (const u of room.unsubs) u();
  room.unsubs = [];
}

function closeRoom() {
  if (!room) return;
  stopListening();
  room = null;
  sendEvent("roomClosed", null);
}

async function createAs(id, code, storyId, language, me) {
  const r = ref(id.db, "rooms/" + code);
  try {
    await withTimeout(set(r, { host: id.uid, storyId: storyId || "", language: language || "", state: "lobby", createdAt: serverTimestamp() }), writeMs, "Creating the room");
  } catch (e) {
    if (timedOut(e)) { remove(r).catch(() => {}); throw e; } // the write stays queued: undo it if it lands
    if (!denied(e)) throw e;
    // Refused: either a room with this code exists (the rules allow a create only where there is none), or the database
    // does not accept this user. Only an existing host tells the two apart.
    let host = null;
    try { host = (await withTimeout(get(ref(id.db, "rooms/" + code + "/host")), writeMs, "Reading the room")).val(); } catch { /* refused too */ }
    if (host !== null) throw new BridgeError("taken", "That room code is taken.");
    throw new BridgeError("denied", "The Realtime Database refused this user.");
  }
  room = { code, uid: id.uid, db: id.db, me: { ...me, seat: 0 }, unsubs: [], primed: false, answersSeen: -1, nextAnswer: 0 };
  try {
    await withTimeout(seat(room.me), writeMs, "Taking a seat");
  } catch (e) {
    room = null;
    remove(r).catch(() => {});
    throw e;
  }
  listen();
  return { code, uid: id.uid, identity: identityOut(id), host: id.uid, storyId, language, state: "lobby", createdAt: Date.now() };
}

async function roomCreate({ code, storyId, language, me }) {
  if (room) throw new BridgeError("bad_request", "Already in a room.");
  // A second try (as the circle identity) takes a fresh code: the first write may still land later.
  return roomIdentity((id, retry) => createAs(id, retry ? newRoomCode() : code, storyId, language, me), me && me.platform);
}

async function joinAs(id, code, me, maxPlayers, serverNow) {
  const base = "rooms/" + code;
  const read = async (path) => (await withTimeout(get(ref(id.db, base + "/" + path)), writeMs, "Reading the room")).val();
  let host;
  // host is readable by anyone signed in, so a refusal means the database did not accept this user
  try { host = await read("host"); } catch (e) { if (denied(e)) throw new BridgeError("denied", "The Realtime Database refused this user."); throw e; }
  if (host === null) throw new BridgeError("not_found", "No room " + code + ".");
  const createdAt = (await read("createdAt")) || 0;
  if (serverNow - createdAt > 2 * 60 * 60 * 1000) throw new BridgeError("expired", "Room " + code + " has expired.");
  const players = (await read("players")) || {};
  host = await awaitHandover(read, host, id.uid, players);
  let seatNo = players[id.uid] ? players[id.uid].seat : -1;
  for (let s = 0; seatNo < 0 && s < maxPlayers; s++) if (!Object.values(players).some((p) => p && p.seat === s)) seatNo = s;
  if (seatNo < 0) throw new BridgeError("full", "Room " + code + " is full.");
  room = { code, uid: id.uid, db: id.db, me: { ...me, seat: seatNo }, unsubs: [], primed: false, answersSeen: -1, nextAnswer: 0 };
  try {
    await withTimeout(seat(room.me), writeMs, "Taking a seat");
    // two players may have taken the same seat at once: the lower uid keeps it
    const after = (await read("players")) || {};
    if (Object.entries(after).some(([uid, p]) => uid !== id.uid && p && p.seat === seatNo && uid < id.uid)) throw new BridgeError("full", "Room " + code + " is full.");
  } catch (e) {
    await remove(roomRef("players/" + id.uid)).catch(() => {});
    room = null;
    throw e;
  }
  listen();
  return { uid: id.uid, identity: identityOut(id), info: { host, storyId: await read("storyId"), language: await read("language"), state: await read("state"), createdAt }, seat: seatNo };
}

/**
 * Coming back to a room you left as its host while a friend stayed: they take the room as soon as they see you gone, so give
 * them a moment (handoverWaitMs) and come back as a guest. Seating yourself first would make you the host again and pull the
 * story back to wherever your device is. If they never take it (their client is slow or away), carry on as the host.
 */
async function awaitHandover(read, host, uid, players) {
  const othersHere = Object.entries(players).some(([id, p]) => id !== uid && p && p.online);
  if (host !== uid || players[uid] || !othersHere) return host;
  const until = Date.now() + handoverWaitMs;
  while (host === uid && Date.now() < until) {
    await new Promise((resolve) => setTimeout(resolve, Math.min(250, Math.max(1, until - Date.now()))));
    host = await read("host");
    if (host === null) throw new BridgeError("not_found", "The room has closed.");
  }
  if (host === uid) console.warn("Hypa: nobody took the room you left; you are its host again.");
  return host;
}

async function roomJoin({ code, me, maxPlayers, serverNow }) {
  if (room) throw new BridgeError("bad_request", "Already in a room.");
  return roomIdentity((id) => joinAs(id, code, me, maxPlayers, serverNow), me && me.platform);
}

async function roomLeave({ closeRoom: close }) {
  if (!room) return null;
  const r = room;
  stopListening();
  room = null;
  await onDisconnect(ref(r.db, "rooms/" + r.code + "/players/" + r.uid + "/online")).cancel().catch(() => {});
  const path = "rooms/" + r.code + (close ? "" : "/players/" + r.uid);
  await remove(ref(r.db, path)).catch((e) => console.warn("Hypa: leaving the room was not recorded (" + (e.code || e.name) + ")."));
  return null;
}

function inRoom() { if (!room) throw new BridgeError("not_in_room", "Not in a room."); }

async function roomSetState({ state }) { inRoom(); await set(roomRef("state"), state); return null; }
async function roomSetStory({ storyId, language }) {
  inRoom();
  await set(roomRef("storyId"), String(storyId || "").slice(0, 64));
  await set(roomRef("language"), String(language || "").slice(0, 16));
  return null;
}
async function roomSetClock({ clock }) {
  inRoom();
  await set(roomRef("clock"), { lineIndex: Math.max(0, clock.lineIndex | 0), startedAtServerMs: clock.startedAtServerMs, paused: !!clock.paused });
  return null;
}
// Story results and saved words (G08): users/{uid}/stories/{storyId} and users/{uid}/words/{wordId}. Reads fall back to the
// local cache offline. A story result is merged in a transaction, so two saves keep the higher score. Offline, the result
// is kept in localStorage and that merge runs once the connection is back, including after a reload. Writing the cache
// now would replace another device's higher score.
async function readDoc(ref) {
  try { return await getDoc(ref); } catch { return await getDocFromCache(ref).catch(() => null); }
}

async function getStory({ storyId }) {
  const uid = (await user()).uid;
  const snap = await readDoc(doc(db, "users", uid, "stories", storyId));
  // A result still waiting to be sent (offline, or sending now) counts too, so a read never goes back on it.
  loadPending();
  return mergeStory(snap && snap.exists() ? snap.data() : null, pendingStory(uid, storyId));
}

// Same rules as StoryResult.Merge: a later write must not wipe a higher score or a finished story.
function mergeStory(a, b) {
  if (!a) return b;
  if (!b) return a;
  const newer = (b.updatedAt || 0) > (a.updatedAt || 0) ? b : a;
  const merged = {
    storyId: a.storyId || b.storyId,
    finished: !!(a.finished || b.finished),
    bestGameScore: Math.max(a.bestGameScore | 0, b.bestGameScore | 0),
    gamePlays: Math.max(a.gamePlays | 0, b.gamePlays | 0),
    updatedAt: Math.max(a.updatedAt || 0, b.updatedAt || 0),
  };
  if (newer.lastLineId) merged.lastLineId = newer.lastLineId;
  return merged;
}

// Each pending save has an immutable, unique storage entry. Tabs may send the same entry (the server merge is
// idempotent), but acknowledge only that entry: they never replace or clear another tab's queue.
const PENDING_KEY = "hypa.stories.pending"; // the old whole-queue format, migrated below
const PENDING_PREFIX = PENDING_KEY + ".";
const pendingStories = new Map(); // storage key -> { uid, result }

function storyStore() {
  try {
    const store = globalThis.localStorage;
    if (store && typeof store.getItem === "function") return store;
  } catch { /* a private window can refuse storage */ }
  return null;
}

function loadPending() {
  const store = storyStore();
  if (!store) return;
  // Preserve saves from the previous format. Deterministic migration keys let two tabs migrate the same queue safely.
  try {
    const legacy = JSON.parse(store.getItem(PENDING_KEY) || "null");
    if (legacy && typeof legacy === "object") {
      for (const [key, result] of Object.entries(legacy)) {
        const split = key.indexOf("\n");
        if (split <= 0 || !result || !result.storyId) continue;
        const id = PENDING_PREFIX + "legacy." + encodeURIComponent(key);
        if (!store.getItem(id)) store.setItem(id, JSON.stringify({ uid: key.slice(0, split), result }));
      }
      store.removeItem(PENDING_KEY); // only after all entries have been persisted
    }
  } catch { /* leave an unreadable or unwritable legacy queue intact */ }
  // Read again on each flush/read, since another tab may have queued a result since this page opened.
  try {
    for (let i = 0; i < store.length; i++) {
      const id = store.key(i);
      if (!id || !id.startsWith(PENDING_PREFIX)) continue;
      try {
        const entry = JSON.parse(store.getItem(id));
        if (entry && typeof entry.uid === "string" && entry.uid && entry.result && entry.result.storyId) pendingStories.set(id, entry);
      } catch { /* one malformed entry must not hide the other saves */ }
    }
  } catch { /* storage can become unavailable after opening the page */ }
}

function pendingStory(uid, storyId) {
  let result = null;
  for (const entry of pendingStories.values()) {
    if (entry.uid === uid && entry.result.storyId === storyId) result = mergeStory(result, entry.result);
  }
  return result;
}

function queueStory(uid, result) {
  loadPending();
  const nonce = globalThis.crypto?.randomUUID?.() || Date.now().toString(36) + "-" + Math.random().toString(36).slice(2);
  const id = PENDING_PREFIX + nonce;
  const entry = { uid, result: { ...result } };
  pendingStories.set(id, entry);
  try { storyStore()?.setItem(id, JSON.stringify(entry)); }
  catch { /* storage full: the in-memory queue still retries this visit */ }
  if (flushing) flushAgain = true;
}

function acknowledgeStory(id) {
  pendingStories.delete(id);
  try { storyStore()?.removeItem(id); }
  catch { /* a later visit can resend this immutable entry safely */ }
}

let flushing = null;
let flushAgain = false;

async function sendPending() {
  await ready;
  const uid = auth.currentUser?.uid;
  if (!uid) return true;
  for (const [id, entry] of [...pendingStories]) {
    if (entry.uid !== uid) continue; // keep another account's saves until that account signs in again
    const story = doc(db, "users", uid, "stories", entry.result.storyId);
    try {
      await runTransaction(db, async (tx) => {
        const snap = await tx.get(story);
        tx.set(story, mergeStory(snap.exists() ? snap.data() : null, entry.result));
      });
      acknowledgeStory(id);
    } catch (e) {
      // Drop only a save the server will never accept. A timeout, a busy server, a dead token, or no
      // code at all can clear up, so those stay queued. An account change keeps the save too.
      const switched = auth.currentUser?.uid !== uid;
      if (!switched && (e.code === "permission-denied" || e.code === "invalid-argument" || e.code === "failed-precondition")) {
        console.warn("Hypa: story result not saved (" + e.code + ").");
        acknowledgeStory(id);
        continue;
      }
      if (e.code !== "unavailable") console.warn("Hypa: story result not saved (" + (e.code || e.name) + ").");
      return false;
    }
  }
  return true;
}

function flushStories() {
  loadPending();
  if (flushing) { flushAgain = true; return flushing; }
  flushing = (async () => {
    // A result saved while a send is in flight is not in that send. Loop until the queue caught up.
    // A retryable failure ends the pass, unless a save arrived during it.
    do {
      flushAgain = false;
      if (!await sendPending() && !flushAgain) return;
    } while (flushAgain && pendingStories.size);
  })().finally(() => { flushing = null; });
  return flushing;
}

async function saveStory(result) {
  const u = await user();
  if (!auth.currentUser || auth.currentUser.uid !== u.uid) return null;
  queueStory(u.uid, result);
  await flushStories();
  return null;
}

async function listWords() {
  const ref = collection(db, "users", (await user()).uid, "words");
  let snap;
  try { snap = await getDocs(ref); } catch { return []; }
  return snap.docs.map((d) => d.data());
}

async function saveWord({ id, word }) {
  const u = await user();
  setDoc(doc(db, "users", u.uid, "words", id), word).catch((e) => console.warn("Hypa: word not saved (" + e.code + ")."));
  return null;
}

async function roomUpdateMe({ me }) {
  inRoom();
  room.me = { ...room.me, name: me.name ?? room.me.name, platform: me.platform ?? room.me.platform, handUp: !!me.handUp };
  await set(roomRef("players/" + room.uid), playerEntry(room.me));
  return null;
}
async function roomPose({ pose }) {
  inRoom();
  const p = { h: pose.h, t: pose.t };
  if (pose.l && pose.l.length) p.l = pose.l;
  if (pose.r && pose.r.length) p.r = pose.r;
  set(roomRef("poses/" + room.uid), p).catch(() => {}); // fire and forget: the next pose replaces it
  return null;
}
async function roomAnswer({ sentence }) {
  inRoom();
  const value = { uid: room.uid, q: Math.max(0, sentence.q | 0), i: Math.max(0, sentence.i | 0), text: sentence.text, last: !!sentence.last };
  for (let attempt = 0; ; attempt++) {
    const n = room.nextAnswer++;
    try { await set(roomRef("answers/" + n), value); return null; } catch (e) { if (!denied(e) || attempt >= 2) throw e; } // n taken: next one
  }
}
/**
 * Shared spoken lines (IRoomSync.PublishAudioAsync and friends). The audio goes to audio/{key} first, then its details to
 * audioIndex/{key}, so a listed clip is always there to fetch. Both are write-once in the rules: a refused write because the key
 * is already there means another device published the same line first, and that clip is the one everyone plays.
 */
async function roomAudioPut({ audio }) {
  inRoom();
  const meta = { uid: room.uid, lang: audio.lang, mime: audio.mime, model: audio.model || "", voice: audio.voice || "", sampleRate: audio.sampleRate | 0, bytes: audio.bytes | 0, at: serverTimestamp() };
  for (const [path, value] of [["audio/" + audio.key, { ...meta, data: audio.data }], ["audioIndex/" + audio.key, meta]]) {
    try { await set(roomRef(path), value); }
    catch (e) {
      if (!denied(e)) throw e;
      let there = null;
      try { there = (await get(roomRef(path))).val(); } catch { /* refused: not in the room */ }
      if (there === null) throw audioDenied(); // not "already published": the rules refused this clip
    }
  }
  return null;
}
// The database refused shared audio (rules without audio/audioIndex, e.g. not deployed yet): each device then speaks for itself.
const audioDenied = () => new BridgeError("denied", "The room does not accept shared audio.");
const audioRead = async (path) => { try { return (await get(roomRef(path))).val(); } catch (e) { if (denied(e)) throw audioDenied(); throw e; } };
async function roomAudioList() {
  inRoom();
  const all = (await audioRead("audioIndex")) || {};
  return { clips: Object.entries(all).map(([key, v]) => ({ key, ...v })) };
}
async function roomAudioGet({ key }) {
  inRoom();
  const v = await audioRead("audio/" + key);
  return v ? { clip: { key, ...v } } : { clip: null };
}
async function roomGame({ result }) { inRoom(); await set(roomRef("game/" + room.uid), result); return null; }
async function roomTakeOver() {
  inRoom();
  try { await set(roomRef("host"), room.uid); } catch (e) { if (!denied(e)) throw e; } // someone else was first, or the host is back
  return null;
}

const methods = {
  init, signIn, link, account, idToken: async () => (await user()).getIdToken(), appCheckToken,
  loadProgress, saveProgress, loadProfile, saveProfile, getStory, saveStory, listWords, saveWord, fetchFlags, generate, stream, generateTurn, logRoute, nanoStatus, nanoDownload,
  liveStart, liveSend, liveTool, liveHold,
  roomCreate, roomJoin, roomLeave, roomSetState, roomSetStory, roomSetClock, roomUpdateMe, roomPose, roomAnswer, roomGame, roomTakeOver, roomAudioPut, roomAudioList, roomAudioGet,
};

/** Runs a method. ctx: { emit(chunk), event(name, value), signal }. */
export function call(method, args, ctx) {
  const fn = methods[method];
  if (!fn) return Promise.reject(new BridgeError("bad_request", "Unknown method " + method + "."));
  return Promise.resolve().then(() => fn(args, ctx));
}
