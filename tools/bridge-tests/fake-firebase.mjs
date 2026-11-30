// A scripted stand-in for the parts of the Firebase JS SDK that firebase-bridge.js uses. Every app shares one in-memory
// Realtime Database; each app has its own auth. Tests drive it through globalThis.fake (see reset()).

const fake = (globalThis.fake = globalThis.fake || {});

export function reset() {
  Object.assign(fake, {
    data: {},
    apps: [],             // app names, in the order they were made
    auths: {},            // app name -> auth
    // the player's own auth ("[DEFAULT]")
    mainUser: { uid: "player", isAnonymous: true }, // the saved sign-in, or null
    mainToken: "ok",      // "ok" | "dead" | "hang"
    deadMainUids: null,   // when set, "dead" applies only to these main-app uids (a stale saved user, not a fresh one)
    mainSignIn: "ok",     // what signInAnonymously does on the main app: "ok" | "fail" | "hang"
    // circle apps
    circleSignIn: "ok",   // "ok" | "fail"
    savedCircles: {},     // app name -> uid kept by the browser from an earlier visit
    deadCircles: new Set(), // app names whose saved circle session no longer works
    circleCount: 0,
    // the database, by app name
    denyApps: new Set(),  // every read and write refused
    hangApps: new Set(),  // writes never finish
    denyPaths: [],        // [app or "*", path prefix] refused
    failPaths: [],        // [app or "*", path prefix] fail with a non-permission error
    writes: [],           // [app, path, value]
    removes: [],          // [app, path]
    listeners: [],        // { app, path, fn }
    disconnects: [],      // [app, path]
    signOuts: [],         // app names
    appChecks: [],        // [app name, site key] for each initializeAppCheck
    docs: {},             // Firestore path -> document (what a transaction reads)
    cache: {},            // a possibly stale local cache; an offline save must not write this over docs
    txCode: null,         // when set, runTransaction fails with this code
    txReject: null,       // path -> code; that document's transaction fails, and others still run
    txHold: null,         // a promise runTransaction waits on, so a test can queue another save mid-send
    txTail: null,         // transactions run one after another
  });
}
reset();

const err = (code, message) => Object.assign(new Error(message || code), { code });
const never = () => new Promise(() => {});
const isMain = (name) => name === "[DEFAULT]";
const match = (list, app, path) => list.some(([a, p]) => (a === "*" || a === app) && path.startsWith(p));

function userFor(name, u) {
  return {
    uid: u.uid,
    isAnonymous: u.isAnonymous !== false,
    async getIdToken() {
      if (isMain(name)) {
        if (fake.mainToken === "dead" && (!fake.deadMainUids || fake.deadMainUids.has(u.uid))) throw err("auth/user-token-expired");
        if (fake.mainToken === "hang") return never();
        return "main-token";
      }
      if (fake.deadCircles.has(name)) throw err("auth/invalid-user-token");
      return "circle-token";
    },
  };
}

// ---------- app, auth, App Check ----------
export function initializeApp(config, name = "[DEFAULT]") {
  if (fake.apps.includes(name)) throw err("app/duplicate-app", "Firebase App named '" + name + "' already exists");
  fake.apps.push(name);
  return { name, options: config };
}
export function getAuth(app) {
  if (fake.auths[app.name]) return fake.auths[app.name];
  const saved = isMain(app.name) ? fake.mainUser : fake.savedCircles[app.name] ? { uid: fake.savedCircles[app.name] } : null;
  const auth = { app, currentUser: saved ? userFor(app.name, saved) : null, authStateReady: async () => {} };
  fake.auths[app.name] = auth;
  return auth;
}
export function connectAuthEmulator() {}
export function onAuthStateChanged() { return () => {}; }
export async function signInAnonymously(auth) {
  const name = auth.app.name;
  if (isMain(name)) {
    if (fake.mainSignIn === "fail") throw err("auth/admin-restricted-operation");
    if (fake.mainSignIn === "hang") return never();
    auth.currentUser = userFor(name, { uid: "anon-main" });
  } else {
    if (fake.circleSignIn === "fail") throw err("auth/operation-not-allowed");
    fake.deadCircles.delete(name);
    auth.currentUser = userFor(name, { uid: name + "#" + ++fake.circleCount });
  }
  return { user: auth.currentUser };
}
export async function signOut(auth) { fake.signOuts.push(auth.app.name); auth.currentUser = null; }
export async function linkWithPopup() {}
export async function signInWithCredential() {}
export class GoogleAuthProvider { static credentialFromError() { return null; } }
export class OAuthProvider { static credentialFromError() { return null; } }
export function initializeAppCheck(app, options) { fake.appChecks.push([app.name, options?.provider?.siteKey]); return {}; }
export class ReCaptchaEnterpriseProvider { constructor(siteKey) { this.siteKey = siteKey; } }
export async function getToken() { return { token: "app-check" }; }

// ---------- Firestore, Remote Config, AI: not under test ----------
export function initializeFirestore() { return {}; }
export function connectFirestoreEmulator() {}
export function persistentLocalCache() {}
export function persistentMultipleTabManager() {}
const snap = (data) => ({ exists: () => data != null, data: () => data });
export function doc(_db, ...parts) { return { path: parts.join("/") }; }
export async function getDoc(ref) { return snap(ref && fake.docs[ref.path]); }
export async function getDocFromCache(ref) {
  if (ref && fake.cache && Object.prototype.hasOwnProperty.call(fake.cache, ref.path)) return snap(fake.cache[ref.path]);
  return getDoc(ref);
}
export async function setDoc(ref, data) { if (ref) fake.docs[ref.path] = data; }
export async function runTransaction(_db, update) {
  if (fake.txCode) throw err(fake.txCode);
  if (fake.txHold) await fake.txHold;
  const run = (fake.txTail || Promise.resolve()).then(async () => {
    let written = null;
    await update({
      async get(ref) {
        const code = fake.txReject && fake.txReject[ref.path];
        if (code) throw err(code);
        return snap(fake.docs[ref.path]);
      },
      set(ref, data) { written = [ref.path, data]; },
    });
    if (written) fake.docs[written[0]] = written[1];
  });
  fake.txTail = run.then(() => {}, () => {});
  return run;
}
export function onSnapshot() { return () => {}; }
export function collection() {}
export async function addDoc() {}
export async function getDocs() { return { docs: [] }; }
export function getRemoteConfig() {}
export async function ensureInitialized() {}
export async function fetchAndActivate() {}
export function getAll() { return {}; }
export function getAI() {}
export function getGenerativeModel() {}
export function getLiveGenerativeModel() {}
export class GoogleAIBackend {}
export const InferenceMode = {};
export const InferenceSource = {};
export const ResponseModality = {};

// ---------- Realtime Database ----------
export function getDatabase(app) { return { app }; }
export function connectDatabaseEmulator() {}
export function ref(db, path) { return { db, path, app: db.app.name }; }

const at = (path) => path.split("/").reduce((o, k) => (o == null ? undefined : o[k]), fake.data);
export function read(path) { const v = at(path); return v === undefined ? null : JSON.parse(JSON.stringify(v)); }
export function seed(path, value) { put(path, value); }
function put(path, value) {
  const keys = path.split("/");
  let o = fake.data;
  for (const k of keys.slice(0, -1)) o = o[k] = o[k] && typeof o[k] === "object" ? o[k] : {};
  if (value === null || value === undefined) delete o[keys.at(-1)];
  else o[keys.at(-1)] = value;
}
const fill = (v) => (v && typeof v === "object" && !Array.isArray(v)
  ? (v[".sv"] === "timestamp" ? 1000 : Object.fromEntries(Object.entries(v).map(([k, x]) => [k, fill(x)])))
  : v);

function check(r) {
  if (fake.denyApps.has(r.app) || match(fake.denyPaths, r.app, r.path)) throw err("PERMISSION_DENIED", "permission_denied at " + r.path);
  if (match(fake.failPaths, r.app, r.path)) throw err("unavailable", "the network is down");
}
export async function get(r) { check(r); return { val: () => read(r.path) }; }
export async function set(r, value) {
  if (fake.hangApps.has(r.app)) { fake.writes.push([r.app, r.path, value, "pending"]); return never(); }
  check(r);
  if (/^rooms\/[A-Z]{5}$/.test(r.path) && at(r.path) != null) throw err("PERMISSION_DENIED", "permission_denied: the room exists");
  if (/^rooms\/[A-Z]{5}\/audio(Index)?\/[0-9a-f]{20}$/.test(r.path) && at(r.path) != null) throw err("PERMISSION_DENIED", "permission_denied: a shared clip is never rewritten");
  fake.writes.push([r.app, r.path, value]);
  put(r.path, fill(value));
}
export async function remove(r) { fake.removes.push([r.app, r.path]); put(r.path, null); }
export function onValue(r, fn) {
  const l = { app: r.app, path: r.path, fn };
  fake.listeners.push(l);
  return () => { fake.listeners = fake.listeners.filter((x) => x !== l); };
}
export function onDisconnect(r) {
  return { set: async () => { fake.disconnects.push([r.app, r.path]); }, cancel: async () => {} };
}
export function serverTimestamp() { return { ".sv": "timestamp" }; }

/** Fires .info/connected = true on one app's database, as after a reconnect. */
export function reconnect(app) {
  for (const l of fake.listeners.filter((x) => x.app === app && x.path === ".info/connected")) l.fn({ val: () => true });
}
