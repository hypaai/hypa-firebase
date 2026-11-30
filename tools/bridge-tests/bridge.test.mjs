// Story Circle identity in firebase-bridge.js: a circle is made whatever happens to the player's token, and every circle
// identity is traced to the player's account (circleLinks/{uid}). Run: node --import ./register.mjs --test bridge.test.mjs
import assert from "node:assert/strict";
import { afterEach, beforeEach, describe, it } from "node:test";
import { read, reconnect, reset, seed } from "./fake-firebase.mjs";

const fake = globalThis.fake;
globalThis.location = { hostname: "hypa-firebase.web.app" };
globalThis.self = globalThis; // the browser's global, where the bridge sets FIREBASE_APPCHECK_DEBUG_TOKEN
const BRIDGE = new URL("../../Assets/WebGLTemplates/Hypa/firebase-bridge.js", import.meta.url).href;
const ROOM_CODE = /^[BCDFGHJKLMNPQRSTVWXZ]{5}$/;
const me = { name: "Ada", platform: "web" };

let loads = 0, warnings = [], events = [];
console.warn = (m) => warnings.push(String(m));
const stored = new Map();
globalThis.localStorage = {
  get length() { return stored.size; },
  key: (i) => [...stored.keys()][i] ?? null,
  getItem: (k) => (stored.has(k) ? stored.get(k) : null),
  setItem: (k, v) => stored.set(k, String(v)),
  removeItem: (k) => stored.delete(k),
};

/** A fresh bridge (module state and all), initialised against the fake. */
async function bridge(config = {}) {
  const { call } = await import(BRIDGE + "?fresh=" + ++loads);
  const ctx = { event: (name, value) => events.push([name, value]), emit: () => {} };
  const c = (method, args) => call(method, args, ctx);
  await c("init", { firebase: { projectId: "demo", databaseURL: "https://db.test" }, recaptchaEnterpriseSiteKey: "site", roomTimeoutMs: 40, ...config });
  return c;
}

const create = (c, code = "BCDFG", who = me) => c("roomCreate", { code, storyId: "s1", language: "yo", me: who });
const join = (c, code = "HJKLM", who = me) => c("roomJoin", { code, me: who, maxPlayers: 2, serverNow: 5000 });
const circleApps = () => fake.apps.filter((a) => a.startsWith("hypa-circle"));
const link = (uid) => read("circleLinks/" + uid);
const rejects = (promise, code) => assert.rejects(promise, (e) => { assert.equal(e.code, code); return true; });

function seedRoom(code = "HJKLM", players = { friend: { name: "F", platform: "web", seat: 0, online: true } }, createdAt = 4000) {
  seed("rooms/" + code, { host: "friend", storyId: "s1", language: "yo", state: "lobby", createdAt, players });
}

beforeEach(() => { reset(); stored.clear(); warnings = []; events = []; });

describe("the player's own identity", () => {
  it("an anonymous player with a working token hosts as themselves, and no link is written", async () => {
    const c = await bridge();
    const r = await create(c);
    assert.equal(r.code, "BCDFG");
    assert.equal(r.uid, "player");
    assert.deepEqual(r.identity, { uid: "player", account: "player", accountType: "anonymous", fallback: false, reason: null });
    assert.equal(read("rooms/BCDFG/host"), "player");
    assert.equal(read("circleLinks"), null);
    assert.deepEqual(circleApps(), [], "no circle app is made when it is not needed");
  });

  it("a linked player (Google, Apple) is reported as linked", async () => {
    fake.mainUser = { uid: "player", isAnonymous: false };
    const c = await bridge();
    assert.equal((await create(c)).identity.accountType, "linked");
  });

  it("a first visit with nobody signed in signs in anonymously and uses that", async () => {
    fake.mainUser = null;
    const c = await bridge();
    const r = await create(c);
    assert.equal(r.identity.uid, "anon-main");
    assert.equal(r.identity.fallback, false);
  });

  it("on the emulators a stale saved sign-in is replaced by a fresh one, still the player's own", async () => {
    fake.mainToken = "dead";
    fake.deadMainUids = new Set(["player"]); // the saved user is gone from the restarted emulator; a new one works
    const c = await bridge({ emulators: true });
    const r = await create(c);
    assert.ok(fake.signOuts.includes("[DEFAULT]"), "the stale session was signed out");
    assert.deepEqual(r.identity, { uid: "anon-main", account: "anon-main", accountType: "anonymous", fallback: false, reason: null });
    assert.deepEqual(circleApps(), []);
  });

  it("on the live project a saved sign-in is never signed out, even with a dead token", async () => {
    fake.mainToken = "dead";
    const c = await bridge();
    await create(c);
    assert.ok(!fake.signOuts.includes("[DEFAULT]"), "the player's session, progress and profile stay");
  });

  it("returns uids and why, never a token", async () => {
    const c = await bridge();
    const r = await create(c);
    assert.deepEqual(Object.keys(r.identity).sort(), ["account", "accountType", "fallback", "reason", "uid"]);
    assert.ok(!JSON.stringify(r).includes("token"));
  });
});

describe("every way the player's token can fail, on create", () => {
  it("a dead token: the account's circle identity hosts, the same code, linked to the account", async () => {
    fake.mainToken = "dead";
    const c = await bridge();
    const r = await create(c);
    const uid = r.identity.uid;
    assert.equal(r.code, "BCDFG", "nothing was written as the player, so the code is still free");
    assert.match(uid, /^hypa-circle-player#/);
    assert.deepEqual(r.identity, { uid, account: "player", accountType: "anonymous", fallback: true, reason: "token_failed" });
    assert.equal(read("rooms/BCDFG/host"), uid);
    assert.equal(read(`rooms/BCDFG/players/${uid}/name`), "Ada", "the friend still sees the player's name");
    assert.deepEqual(link(uid), { account: "player", accountType: "anonymous", reason: "token_failed", platform: "web", at: 1000 });
    assert.equal(fake.auths["[DEFAULT]"].currentUser.uid, "player", "the player's own sign-in is untouched");
    assert.ok(!fake.signOuts.includes("[DEFAULT]"));
  });

  it("a linked player's dead token is linked as linked", async () => {
    fake.mainUser = { uid: "player", isAnonymous: false };
    fake.mainToken = "dead";
    const c = await bridge();
    const r = await create(c);
    assert.equal(link(r.identity.uid).accountType, "linked");
    assert.equal(link(r.identity.uid).account, "player");
  });

  it("a token that never comes: token_timeout", async () => {
    fake.mainToken = "hang";
    const c = await bridge();
    const r = await create(c);
    assert.equal(r.identity.reason, "token_timeout");
    assert.equal(r.identity.account, "player");
  });

  it("no sign-in at all: a circle identity for no account", async () => {
    fake.mainUser = null;
    fake.mainSignIn = "fail";
    const c = await bridge();
    const r = await create(c);
    assert.deepEqual(r.identity, { uid: r.identity.uid, account: null, accountType: "none", fallback: true, reason: "no_sign_in" });
    assert.deepEqual(circleApps(), ["hypa-circle"], "the no-account circle app");
    const l = link(r.identity.uid);
    assert.equal(l.account, undefined, "no account field, as the rules want");
    assert.equal(l.accountType, "none");
  });

  it("a sign-in that never finishes counts as no sign-in", async () => {
    fake.mainUser = null;
    fake.mainSignIn = "hang";
    const c = await bridge();
    assert.equal((await create(c)).identity.reason, "no_sign_in");
  });

  it("the database refusing the player: refused, retried with a fresh code", async () => {
    fake.denyApps.add("[DEFAULT]");
    const c = await bridge();
    const r = await create(c);
    assert.equal(r.identity.reason, "refused");
    assert.notEqual(r.code, "BCDFG", "a second try takes a fresh code");
    assert.match(r.code, ROOM_CODE);
    assert.equal(read(`rooms/${r.code}/host`), r.identity.uid);
    assert.equal(read("rooms/BCDFG"), null);
  });

  it("a write as the player that never finishes: write_timeout, fresh code, and the queued write is undone", async () => {
    fake.hangApps.add("[DEFAULT]");
    const c = await bridge();
    const r = await create(c);
    assert.equal(r.identity.reason, "write_timeout");
    assert.notEqual(r.code, "BCDFG");
    assert.ok(fake.removes.some(([app, path]) => app === "[DEFAULT]" && path === "rooms/BCDFG"), "if the queued write lands later it is removed");
  });

  it("a taken code is 'taken' (C# picks another code), not a fallback", async () => {
    seed("rooms/BCDFG", { host: "someone", createdAt: 1 });
    const c = await bridge();
    await rejects(create(c), "taken");
    assert.deepEqual(circleApps(), []);
    assert.equal(read("rooms/BCDFG/host"), "someone", "never overwritten");
  });

  it("refused, and the host can't be read either: the user is refused, not the code taken", async () => {
    fake.denyPaths.push(["[DEFAULT]", "rooms/"]);
    const c = await bridge();
    const r = await create(c);
    assert.equal(r.identity.reason, "refused");
  });

  it("a network error is not mistaken for a refusal", async () => {
    fake.failPaths.push(["*", "rooms/"]);
    const c = await bridge();
    await rejects(create(c), "unavailable");
    assert.deepEqual(circleApps(), [], "a circle identity would fail the same way");
  });

  it("when even the circle identity is refused, the error says so, and a later try is allowed", async () => {
    fake.mainToken = "dead";
    fake.denyApps.add("hypa-circle-player");
    const c = await bridge();
    await rejects(create(c), "denied");
    fake.denyApps.clear();
    const r = await create(c, "NPQRS");
    assert.equal(r.code, "NPQRS", "not stuck 'already in a room'");
  });

  it("when the circle identity can't sign in, the error reaches C#", async () => {
    fake.mainToken = "dead";
    fake.circleSignIn = "fail";
    const c = await bridge();
    await rejects(create(c), "auth/operation-not-allowed");
  });

  it("a link that can't be written never stops the circle", async () => {
    fake.mainToken = "dead";
    fake.denyPaths.push(["*", "circleLinks/"]);
    const c = await bridge();
    const r = await create(c);
    assert.equal(read(`rooms/${r.code}/host`), r.identity.uid);
    assert.ok(warnings.some((w) => w.includes("circle link was not recorded")));
  });

  it("a seat that can't be taken removes the new room", async () => {
    fake.failPaths.push(["*", "rooms/BCDFG/players"]);
    const c = await bridge();
    await rejects(create(c), "unavailable");
    assert.equal(read("rooms/BCDFG"), null);
    const r = await create(c, "NPQRS");
    assert.equal(r.code, "NPQRS");
  });

  it("no Realtime Database configured: not_configured, no fallback", async () => {
    const { call } = await import(BRIDGE + "?fresh=" + ++loads);
    const ctx = { event: () => {}, emit: () => {} };
    await call("init", { firebase: { projectId: "demo" }, roomTimeoutMs: 40 }, ctx);
    await rejects(call("roomCreate", { code: "BCDFG", me }, ctx), "not_configured");
    assert.deepEqual(circleApps(), []);
  });

  it("one room at a time", async () => {
    const c = await bridge();
    await create(c);
    await rejects(create(c, "NPQRS"), "bad_request");
  });
});

describe("the circle identity", () => {
  it("is one per account, kept across rooms; another account gets its own", async () => {
    fake.mainToken = "dead";
    const c = await bridge();
    const first = (await create(c)).identity.uid;
    await c("roomLeave", { closeRoom: true });
    const second = (await create(c, "NPQRS")).identity.uid;
    assert.equal(second, first, "the same account comes back as the same circle identity");
    await c("roomLeave", { closeRoom: true });

    fake.auths["[DEFAULT]"].currentUser = { uid: "sister", isAnonymous: true, getIdToken: async () => { throw Object.assign(new Error(), { code: "auth/user-disabled" }); } };
    const third = await create(c, "TVWXZ");
    assert.notEqual(third.identity.uid, first, "a different account on the same browser never shares it");
    assert.equal(third.identity.account, "sister");
    assert.deepEqual(circleApps(), ["hypa-circle-player", "hypa-circle-sister"]);
  });

  it("comes back from an earlier visit", async () => {
    fake.mainToken = "dead";
    fake.savedCircles["hypa-circle-player"] = "kept-circle-uid";
    const c = await bridge();
    assert.equal((await create(c)).identity.uid, "kept-circle-uid");
  });

  it("whose saved session is dead signs in again", async () => {
    fake.mainToken = "dead";
    fake.savedCircles["hypa-circle-player"] = "old-circle-uid";
    fake.deadCircles.add("hypa-circle-player");
    const c = await bridge();
    const r = await create(c);
    assert.notEqual(r.identity.uid, "old-circle-uid");
    assert.ok(fake.signOuts.includes("hypa-circle-player"));
  });

  it("does everything in the room under its own uid, on its own database", async () => {
    fake.mainToken = "dead";
    const c = await bridge();
    const { identity: { uid }, code } = await create(c);
    fake.writes = [];
    await c("roomUpdateMe", { me: { name: "Ada", handUp: true } });
    await c("roomPose", { pose: { h: [0, 1.6, 0, 0, 0, 0, 1], l: [], r: [], t: 5 } });
    await c("roomAnswer", { sentence: { q: 0, i: 0, text: "A gift.", last: true } });
    await c("roomGame", { result: { startedAt: 1, finishedMs: 2, score: 3 } });
    await c("roomSetState", { state: "story" });
    assert.ok(fake.writes.length >= 5);
    assert.ok(fake.writes.every(([app]) => app === "hypa-circle-player"), "never the player's own database connection");
    assert.equal(read(`rooms/${code}/answers/0/uid`), uid);
    assert.equal(read(`rooms/${code}/game/${uid}/score`), 3);
    assert.equal(read(`rooms/${code}/players/${uid}/handUp`), true);
    assert.ok(fake.disconnects.some(([app, path]) => app === "hypa-circle-player" && path === `rooms/${code}/players/${uid}/online`));
  });

  it("leaves the room as itself", async () => {
    fake.mainToken = "dead";
    const c = await bridge();
    const { code } = await create(c);
    await c("roomLeave", { closeRoom: true });
    assert.equal(read("rooms/" + code), null);
    assert.ok(fake.removes.some(([app, path]) => app === "hypa-circle-player" && path === "rooms/" + code));
    assert.ok(link(fake.auths["hypa-circle-player"].currentUser.uid), "the link outlives the room, for tracing later");
  });

  it("is seated again after its own connection comes back, not the player's", async () => {
    fake.mainToken = "dead";
    const c = await bridge();
    const { code, identity: { uid } } = await create(c);
    fake.writes = [];
    reconnect("[DEFAULT]");
    await new Promise((r) => setTimeout(r, 5));
    assert.equal(fake.writes.length, 0, "the player's connection says nothing about the circle's");
    reconnect("hypa-circle-player");
    await new Promise((r) => setTimeout(r, 5));
    assert.ok(fake.writes.some(([app, path]) => app === "hypa-circle-player" && path === `rooms/${code}/players/${uid}`));
  });
});

describe("joining", () => {
  it("as a working player", async () => {
    seedRoom();
    const c = await bridge();
    const r = await join(c);
    assert.equal(r.identity.uid, "player");
    assert.equal(r.seat, 1);
    assert.equal(r.info.host, "friend");
    assert.equal(read("circleLinks"), null);
  });

  it("with a dead token, as the circle identity, linked to the account", async () => {
    seedRoom();
    fake.mainToken = "dead";
    const c = await bridge();
    const r = await join(c);
    assert.equal(r.identity.fallback, true);
    assert.equal(read(`rooms/HJKLM/players/${r.identity.uid}/seat`), 1);
    assert.equal(link(r.identity.uid).account, "player");
  });

  it("refused as the player: retried as the circle identity", async () => {
    seedRoom();
    fake.denyApps.add("[DEFAULT]");
    const c = await bridge();
    const r = await join(c);
    assert.equal(r.identity.reason, "refused");
    assert.equal(read("rooms/HJKLM/players/player"), null);
  });

  it("a missing room is not_found, with no fallback", async () => {
    const c = await bridge();
    await rejects(join(c), "not_found");
    assert.deepEqual(circleApps(), []);
  });

  it("a full room is full", async () => {
    seedRoom("HJKLM", { a: { seat: 0, online: true }, b: { seat: 1, online: true } });
    const c = await bridge();
    await rejects(join(c), "full");
  });

  it("an expired room is expired", async () => {
    seedRoom("HJKLM", undefined, 5000 - 2 * 60 * 60 * 1000 - 1);
    const c = await bridge();
    await rejects(join(c), "expired");
  });

  it("refused even as the circle identity: 'denied', so C# says to check the connection", async () => {
    seedRoom();
    fake.denyApps.add("[DEFAULT]");
    fake.denyApps.add("hypa-circle-player");
    const c = await bridge();
    await rejects(join(c), "denied");
  });

  it("rejoining keeps the circle identity's seat", async () => {
    seedRoom();
    fake.mainToken = "dead";
    fake.savedCircles["hypa-circle-player"] = "kept";
    seed("rooms/HJKLM/players/kept", { name: "Ada", platform: "web", seat: 1, online: false });
    const c = await bridge();
    const r = await join(c);
    assert.equal(r.seat, 1);
    assert.equal(read("rooms/HJKLM/players/kept/online"), true);
  });
});

describe("leaving and coming back", () => {
  const leftAsHost = (host = "player", friendOnline = true) => seed("rooms/HJKLM", {
    host, storyId: "s1", language: "yo", state: "story", createdAt: 4000,
    players: { friend: { name: "F", platform: "web", seat: 1, online: friendOnline } },
  });

  it("a guest who left rejoins into the seat they left", async () => {
    seedRoom();
    const c = await bridge();
    await join(c);
    await c("roomLeave", { closeRoom: false });
    assert.equal(read("rooms/HJKLM/players/player"), null);
    assert.ok(read("rooms/HJKLM"), "the friend keeps the room");
    const r = await join(c);
    assert.equal(r.seat, 1);
    assert.equal(r.info.host, "friend");
  });

  it("leaving stops the old room's listeners, and rejoining starts new ones", async () => {
    seedRoom();
    const c = await bridge();
    await join(c);
    const roomListeners = () => fake.listeners.filter((l) => l.path.startsWith("rooms/HJKLM")).length;
    assert.ok(roomListeners() > 0);
    await c("roomLeave", { closeRoom: false });
    assert.equal(roomListeners(), 0);
    await join(c);
    assert.ok(roomListeners() > 0);
  });

  it("left as host: waits for the friend to take the room, then comes back as a guest", async () => {
    leftAsHost();
    const c = await bridge({ roomHandoverWaitMs: 3000 });
    setTimeout(() => seed("rooms/HJKLM/host", "friend"), 60);
    const r = await join(c);
    assert.equal(r.info.host, "friend");
    assert.equal(r.seat, 0, "the seat left free");
  });

  it("left as host and nobody takes the room: back as its host after the wait", async () => {
    leftAsHost();
    const c = await bridge({ roomHandoverWaitMs: 80 });
    const r = await join(c);
    assert.equal(r.info.host, "player");
    assert.ok(warnings.some((w) => w.includes("nobody took the room you left")));
  });

  it("left as host and the room closes while waiting: not_found, and nothing is left behind", async () => {
    leftAsHost();
    const c = await bridge({ roomHandoverWaitMs: 3000 });
    setTimeout(() => seed("rooms/HJKLM", null), 60);
    await rejects(join(c), "not_found");
    assert.equal(read("rooms/HJKLM"), null);
    await rejects(join(c), "not_found");
  });

  it("left as host with the friend offline: no wait", async () => {
    leftAsHost("player", false);
    const c = await bridge({ roomHandoverWaitMs: 60000 });
    const t0 = Date.now();
    const r = await join(c);
    assert.ok(Date.now() - t0 < 2000);
    assert.equal(r.info.host, "player");
  });

  it("a host who was alone closes the room, so there is nothing to rejoin", async () => {
    const c = await bridge();
    const { code } = await create(c);
    await c("roomLeave", { closeRoom: true });
    await rejects(join(c, code), "not_found");
  });

  it("the circle identity waits for the handover too, and keeps its uid", async () => {
    fake.mainToken = "dead";
    fake.savedCircles["hypa-circle-player"] = "kept";
    leftAsHost("kept");
    const c = await bridge({ roomHandoverWaitMs: 3000 });
    setTimeout(() => seed("rooms/HJKLM/host", "friend"), 60);
    const r = await join(c);
    assert.equal(r.identity.uid, "kept");
    assert.equal(r.info.host, "friend");
  });
});

describe("the host picks the next story", () => {
  it("roomSetStory writes the room's story and language, trimmed to the rules' limits", async () => {
    const c = await bridge();
    const { code } = await create(c);
    await c("roomSetStory", { storyId: "seven-hot-stones", language: "en" });
    assert.equal(read(`rooms/${code}/storyId`), "seven-hot-stones");
    assert.equal(read(`rooms/${code}/language`), "en");
    await c("roomSetStory", { storyId: "x".repeat(80), language: "y".repeat(20) });
    assert.equal(read(`rooms/${code}/storyId`).length, 64);
    assert.equal(read(`rooms/${code}/language`).length, 16);
  });

  it("outside a room it is refused", async () => {
    const c = await bridge();
    await rejects(c("roomSetStory", { storyId: "s2", language: "en" }), "not_in_room");
  });

  it("a guest listens to the room's story and language, so the host's pick reaches them", async () => {
    seedRoom();
    const c = await bridge();
    await join(c);
    const paths = fake.listeners.map((l) => l.path);
    assert.ok(paths.includes("rooms/HJKLM/storyId"));
    assert.ok(paths.includes("rooms/HJKLM/language"));
    const l = fake.listeners.find((x) => x.path === "rooms/HJKLM/storyId");
    l.fn({ val: () => "seven-hot-stones" });
    assert.deepEqual(events.at(-1), ["roomStory", "seven-hot-stones"]);
  });

  it("a circle identity's pick goes through its own connection", async () => {
    fake.mainToken = "dead";
    const c = await bridge();
    await create(c);
    fake.writes = [];
    await c("roomSetStory", { storyId: "s2", language: "en" });
    assert.ok(fake.writes.length === 2 && fake.writes.every(([app]) => app === "hypa-circle-player"));
  });
});

describe("App Check on a local page (the debug token)", () => {
  // bridge() starts at hypa-firebase.web.app; these pages are local
  const clear = () => { delete globalThis.FIREBASE_APPCHECK_DEBUG_TOKEN; delete globalThis.HYPA_APPCHECK_DEBUG_TOKEN; };
  const onPage = (host) => { globalThis.location = { hostname: host }; clear(); };
  afterEach(() => { globalThis.location = { hostname: "hypa-firebase.web.app" }; clear(); });

  it("uses the token tools/live-web.mjs hands the page (.env.local) when the build carries none", async () => {
    onPage("localhost");
    globalThis.HYPA_APPCHECK_DEBUG_TOKEN = "env-token";
    await bridge({ recaptchaEnterpriseSiteKey: "" });
    assert.equal(globalThis.FIREBASE_APPCHECK_DEBUG_TOKEN, "env-token");
    assert.equal(fake.appChecks.length, 1, "App Check is on with no site key");
  });

  it("a token handed to a public page is ignored", async () => {
    onPage("hypa-firebase.web.app");
    globalThis.HYPA_APPCHECK_DEBUG_TOKEN = "env-token";
    await bridge({ recaptchaEnterpriseSiteKey: "real-key" });
    assert.equal(globalThis.FIREBASE_APPCHECK_DEBUG_TOKEN, undefined);
  });

  it("uses the shared debug token and starts App Check even with no reCAPTCHA site key", async () => {
    onPage("localhost");
    await bridge({ recaptchaEnterpriseSiteKey: "", appCheckDebugToken: "shared-token" });
    assert.equal(globalThis.FIREBASE_APPCHECK_DEBUG_TOKEN, "shared-token");
    assert.equal(fake.appChecks.length, 1, "App Check is on, so the live services accept the page");
    assert.ok(!warnings.some((w) => w.includes("App Check is off")));
  });

  it("the circle identity's app gets App Check too", async () => {
    onPage("192.168.1.20");
    fake.mainToken = "dead";
    const c = await bridge({ recaptchaEnterpriseSiteKey: "", appCheckDebugToken: "shared-token" });
    await create(c);
    assert.deepEqual(fake.appChecks.map(([app]) => app).sort(), ["[DEFAULT]", "hypa-circle-player"]);
  });

  it("with a site key, the site key is used (the debug token still applies on a local page)", async () => {
    onPage("localhost");
    await bridge({ recaptchaEnterpriseSiteKey: "real-key", appCheckDebugToken: "shared-token" });
    assert.deepEqual(fake.appChecks[0], ["[DEFAULT]", "real-key"]);
  });

  it("a public page never uses a debug token, even if a build carries one", async () => {
    onPage("hypa-firebase.web.app");
    await bridge({ recaptchaEnterpriseSiteKey: "real-key", appCheckDebugToken: "shared-token" });
    assert.equal(globalThis.FIREBASE_APPCHECK_DEBUG_TOKEN, undefined);
    assert.deepEqual(fake.appChecks[0], ["[DEFAULT]", "real-key"]);
  });

  it("a public page with no site key: App Check off, and it says so", async () => {
    onPage("hypa-firebase.web.app");
    await bridge({ recaptchaEnterpriseSiteKey: "", appCheckDebugToken: "shared-token" });
    assert.equal(fake.appChecks.length, 0);
    assert.ok(warnings.some((w) => w.includes("App Check is off")));
  });

  it("a local page with no token asks the SDK to print one", async () => {
    onPage("localhost");
    await bridge({ recaptchaEnterpriseSiteKey: "real-key" });
    assert.equal(globalThis.FIREBASE_APPCHECK_DEBUG_TOKEN, true);
  });
});

describe("story results", () => {
  it("a later save keeps the higher score and a finished story", async () => {
    const c = await bridge();
    await c("saveStory", { storyId: "s", finished: false, bestGameScore: 80, gamePlays: 1, updatedAt: 1 });
    await c("saveStory", { storyId: "s", finished: true, bestGameScore: 0, gamePlays: 0, lastLineId: "end", updatedAt: 2 });
    const saved = await c("getStory", { storyId: "s" });
    assert.equal(saved.bestGameScore, 80);
    assert.equal(saved.finished, true);
    assert.equal(saved.lastLineId, "end");
    assert.equal(saved.gamePlays, 1);
  });

  it("an offline save waits, then merges with the server copy", async () => {
    fake.docs["users/player/stories/s"] = { storyId: "s", finished: true, bestGameScore: 80, gamePlays: 3, updatedAt: 5, lastLineId: "end" };
    fake.cache["users/player/stories/s"] = { storyId: "s", finished: false, bestGameScore: 10, gamePlays: 1, updatedAt: 1 };
    fake.txCode = "unavailable";
    const c = await bridge();
    await c("saveStory", { storyId: "s", finished: false, bestGameScore: 20, gamePlays: 1, updatedAt: 2 });
    assert.equal(fake.docs["users/player/stories/s"].bestGameScore, 80, "the stale cache was not written over the server");
    assert.equal(fake.docs["users/player/stories/s"].finished, true);
    fake.txCode = null;
    await c("saveStory", { storyId: "s", finished: false, bestGameScore: 20, gamePlays: 1, updatedAt: 3 });
    assert.equal(fake.docs["users/player/stories/s"].bestGameScore, 80);
    assert.equal(fake.docs["users/player/stories/s"].finished, true);
    assert.equal(fake.docs["users/player/stories/s"].lastLineId, "end");
  });

  it("an offline save is still there after a reload", async () => {
    fake.docs["users/player/stories/s"] = { storyId: "s", finished: false, bestGameScore: 80, gamePlays: 1, updatedAt: 1 };
    fake.txCode = "unavailable";
    const c = await bridge();
    await c("saveStory", { storyId: "s", finished: true, bestGameScore: 100, gamePlays: 2, lastLineId: "end", updatedAt: 4 });
    assert.equal(fake.docs["users/player/stories/s"].bestGameScore, 80, "nothing is written while offline");
    const queued = [...stored.values()].map(JSON.parse);
    assert.equal(queued[0].result.bestGameScore, 100);
    assert.equal(queued[0].result.finished, true);
    const server = fake.docs["users/player/stories/s"];
    reset(); // a new page: Firebase apps start over, the saved queue and the server document stay
    fake.docs["users/player/stories/s"] = server;
    const reloaded = await bridge();
    const saved = await reloaded("getStory", { storyId: "s" });
    assert.equal(saved.bestGameScore, 100);
    assert.equal(saved.finished, true);
    assert.equal(saved.lastLineId, "end");
    for (let i = 0; i < 20 && stored.size; i++) await new Promise((r) => setTimeout(r, 0));
    assert.equal(stored.size, 0);
    assert.equal(fake.docs["users/player/stories/s"].bestGameScore, 100, "the queued result reached the server");
  });

  // Separate module instances model tabs; their Firebase apps are separate, while storage and server docs are shared.
  async function anotherTab() {
    fake.apps = [];
    fake.auths = {};
    return bridge();
  }

  async function waitForQueue() {
    for (let i = 0; i < 50 && stored.size; i++) await new Promise((r) => setTimeout(r, 0));
    assert.equal(stored.size, 0, "all persisted entries were acknowledged");
  }

  it("two offline tabs preserve both results across closing and reopening", async () => {
    const a = await bridge();
    const b = await anotherTab();
    fake.txCode = "unavailable";
    await a("saveStory", { storyId: "s", finished: true, bestGameScore: 100, gamePlays: 2, updatedAt: 2 });
    await b("saveStory", { storyId: "s", finished: false, bestGameScore: 20, gamePlays: 1, updatedAt: 3 });
    await b("saveStory", { storyId: "other", finished: true, bestGameScore: 30, gamePlays: 1, updatedAt: 4 });
    assert.equal(stored.size, 3, "each tab's saves have their own durable entries");
    reset(); // both tabs close, and a fresh page opens online with only shared storage left
    const reopened = await bridge();
    await waitForQueue();
    const saved = await reopened("getStory", { storyId: "s" });
    assert.equal(saved.bestGameScore, 100);
    assert.equal(saved.finished, true);
    assert.equal((await reopened("getStory", { storyId: "other" })).bestGameScore, 30);
  });

  it("acknowledging one tab's send cannot erase another tab's offline save", async () => {
    const a = await bridge();
    const b = await anotherTab();
    let release;
    fake.txHold = new Promise((r) => { release = r; });
    const first = a("saveStory", { storyId: "s", finished: false, bestGameScore: 10, gamePlays: 1, updatedAt: 1 });
    await new Promise((r) => setTimeout(r, 20));
    fake.txCode = "unavailable"; // tab B's send fails while tab A's already-started send can still succeed
    await b("saveStory", { storyId: "s", finished: true, bestGameScore: 100, gamePlays: 2, updatedAt: 2 });
    release();
    await first;
    assert.equal(stored.size, 1, "acknowledging A leaves B's unsent entry intact");
    const server = fake.docs["users/player/stories/s"];
    reset(); // close both tabs and recover only what was persisted
    fake.docs["users/player/stories/s"] = server;
    await bridge();
    await waitForQueue();
    assert.equal(fake.docs["users/player/stories/s"].bestGameScore, 100);
    assert.equal(fake.docs["users/player/stories/s"].finished, true);
  });

  it("restores another account's queued result without sending or deleting it", async () => {
    fake.txCode = "unavailable";
    const a = await bridge();
    await a("saveStory", { storyId: "s", finished: true, bestGameScore: 100, gamePlays: 1, updatedAt: 1 });
    reset();
    fake.mainUser = { uid: "other-account", isAnonymous: false };
    const b = await bridge();
    assert.equal((await b("getStory", { storyId: "s" })), null);
    assert.equal(stored.size, 1, "the previous account's save is retained");
    assert.equal(fake.docs["users/player/stories/s"], undefined);
    reset();
    await bridge();
    await waitForQueue();
    assert.equal(fake.docs["users/player/stories/s"].bestGameScore, 100);
  });

  it("start-up does not wait for a queued result to send", async () => {
    localStorage.setItem("hypa.stories.pending", JSON.stringify({ "player\ns": { storyId: "s", finished: true, bestGameScore: 50, gamePlays: 1, updatedAt: 4 } }));
    let release;
    fake.txHold = new Promise((r) => { release = r; }); // the send hangs, as an offline transaction can
    const c = await bridge(); // init resolved while the send is still waiting
    const saved = await c("getStory", { storyId: "s" });
    assert.equal(saved.bestGameScore, 50, "a read includes the queued result");
    assert.equal(fake.docs["users/player/stories/s"], undefined, "the send was still waiting");
    release();
  });

  it("a save the server rejects is dropped so a later save still arrives", async () => {
    fake.txReject = { "users/player/stories/bad": "permission-denied" };
    const c = await bridge();
    await c("saveStory", { storyId: "bad", finished: true, bestGameScore: 10, gamePlays: 1, updatedAt: 1 });
    await c("saveStory", { storyId: "ok", finished: true, bestGameScore: 40, gamePlays: 1, updatedAt: 2 });
    assert.equal(fake.docs["users/player/stories/bad"], undefined);
    assert.equal(fake.docs["users/player/stories/ok"].bestGameScore, 40);
    assert.equal(stored.size, 0, "the rejected save is dropped and the later one is acknowledged");
  });

  it("a save that times out is kept", async () => {
    fake.txReject = { "users/player/stories/s": "deadline-exceeded" };
    const c = await bridge();
    await c("saveStory", { storyId: "s", finished: true, bestGameScore: 40, gamePlays: 1, updatedAt: 1 });
    assert.equal(fake.docs["users/player/stories/s"], undefined);
    assert.equal(stored.size, 1, "a timeout can clear, so the finished story stays queued");
  });

  it("an account change during a send keeps that save", async () => {
    let release;
    fake.txHold = new Promise((r) => { release = r; });
    const c = await bridge();
    const pending = c("saveStory", { storyId: "s", finished: true, bestGameScore: 70, gamePlays: 1, updatedAt: 1 });
    await new Promise((r) => setTimeout(r, 20));
    fake.auths["[DEFAULT]"].currentUser = { uid: "other-account", isAnonymous: false, getIdToken: async () => "t" };
    fake.txReject = { "users/player/stories/s": "permission-denied" };
    release();
    await pending;
    assert.equal(fake.docs["users/player/stories/s"], undefined);
    assert.equal(stored.size, 1, "the save stays until this account signs in again");
  });

  it("a save that arrives while another is sending is sent too", async () => {
    let release;
    fake.txHold = new Promise((r) => { release = r; });
    const c = await bridge();
    const first = c("saveStory", { storyId: "s", finished: false, bestGameScore: 10, gamePlays: 1, updatedAt: 1 });
    await new Promise((r) => setTimeout(r, 20));
    const second = c("saveStory", { storyId: "s", finished: true, bestGameScore: 40, gamePlays: 1, lastLineId: "end", updatedAt: 2 });
    release();
    await Promise.all([first, second]);
    const saved = fake.docs["users/player/stories/s"];
    assert.equal(saved.bestGameScore, 40);
    assert.equal(saved.finished, true);
    assert.equal(saved.lastLineId, "end");
  });

  it("two saves at once keep the higher score", async () => {
    const c = await bridge();
    await Promise.all([
      c("saveStory", { storyId: "s", finished: false, bestGameScore: 80, gamePlays: 2, updatedAt: 1 }),
      c("saveStory", { storyId: "s", finished: true, bestGameScore: 40, gamePlays: 1, lastLineId: "end", updatedAt: 2 }),
    ]);
    const saved = await c("getStory", { storyId: "s" });
    assert.equal(saved.bestGameScore, 80);
    assert.equal(saved.finished, true);
  });
});

describe("shared spoken lines", () => {
  const KEY = "0123456789abcdef0123", OTHER = "fedcba9876543210fedc";
  const clip = (over = {}) => ({ key: KEY, lang: "yo", mime: "audio/wav", model: "hypaai/voice", voice: "Ada", sampleRate: 24000, bytes: 4, data: "AAAA", ...over });

  it("publishes the audio, then its listing, and the other player reads both", async () => {
    const c = await bridge();
    const { code, identity: { uid } } = await create(c);
    await c("roomAudioPut", { audio: clip() });
    assert.equal(read(`rooms/${code}/audio/${KEY}/data`), "AAAA");
    assert.equal(read(`rooms/${code}/audio/${KEY}/uid`), uid);
    assert.equal(read(`rooms/${code}/audioIndex/${KEY}/voice`), "Ada");
    assert.equal(read(`rooms/${code}/audioIndex/${KEY}/data`), null, "the listing carries no audio");
    const order = fake.writes.map(([, path]) => path).filter((p) => p.includes("/audio"));
    assert.deepEqual(order, [`rooms/${code}/audio/${KEY}`, `rooms/${code}/audioIndex/${KEY}`], "the audio first, so a listed clip is always there");
    const list = await c("roomAudioList");
    assert.deepEqual(list.clips.map((x) => x.key), [KEY]);
    assert.equal(list.clips[0].data, undefined);
    assert.equal((await c("roomAudioGet", { key: KEY })).clip.data, "AAAA");
  });

  it("answers null for a clip that is not there, and an empty list for a room with none", async () => {
    const c = await bridge();
    await create(c);
    assert.deepEqual((await c("roomAudioList")).clips, []);
    assert.equal((await c("roomAudioGet", { key: OTHER })).clip, null);
  });

  it("keeps the first clip when the same line is published twice, and does not fail", async () => {
    const c = await bridge();
    const { code } = await create(c);
    await c("roomAudioPut", { audio: clip({ data: "AAAA" }) });
    await c("roomAudioPut", { audio: clip({ data: "BBBB" }) }); // refused by the rules: already there, which is fine
    assert.equal(read(`rooms/${code}/audio/${KEY}/data`), "AAAA");
  });

  it("finishes a half-done publish: the audio was there, the listing was not", async () => {
    const c = await bridge();
    const { code, identity: { uid } } = await create(c);
    seed(`rooms/${code}/audio/${KEY}`, { uid, lang: "yo", mime: "audio/wav", bytes: 4, at: 1, data: "AAAA" });
    await c("roomAudioPut", { audio: clip() });
    assert.equal(read(`rooms/${code}/audioIndex/${KEY}/lang`), "yo");
  });

  it("reports a refusal that is not 'already published'", async () => {
    const c = await bridge();
    const { code } = await create(c);
    fake.denyPaths.push(["*", `rooms/${code}/audio`]);
    await rejects(c("roomAudioPut", { audio: clip() }), "denied");
    assert.equal(read(`rooms/${code}/audio/${KEY}`), null);
  });

  it("says 'denied' when the rules carry no audio at all (not yet deployed), so each device speaks for itself", async () => {
    const c = await bridge();
    const { code } = await create(c);
    fake.denyPaths.push(["*", `rooms/${code}/audio`]); // also covers audioIndex
    await rejects(c("roomAudioList"), "denied");
    await rejects(c("roomAudioGet", { key: KEY }), "denied");
  });

  it("needs a room", async () => {
    const c = await bridge();
    await rejects(c("roomAudioPut", { audio: clip() }), "not_in_room");
    await rejects(c("roomAudioList"), "not_in_room");
    await rejects(c("roomAudioGet", { key: KEY }), "not_in_room");
  });
});
