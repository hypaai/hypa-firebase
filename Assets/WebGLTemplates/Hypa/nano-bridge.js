// Chrome's on-device model is independent of Firebase and its remote SDK.
class BridgeError extends Error {
  constructor(code, message) { super(message); this.code = code; }
}

// The languages the router may send on device (Remote Config route_on_device_langs). Chrome checks availability per language.
const ON_DEVICE = {
  expectedInputs: [{ type: "text", languages: ["en", "es", "fr"] }],
  expectedOutputs: [{ type: "text", languages: ["en", "es", "fr"] }],
};

async function nanoStatus() {
  if (!("LanguageModel" in self)) return "unavailable";
  const gate = withTimeoutSignal(null, 2000);
  try {
    const status = await waitForModel(self.LanguageModel.availability(ON_DEVICE), gate.signal);
    if (status === "available") warmBaseSession();
    return status;
  } catch (e) {
    if (gate.didTimeout()) return "unavailable";
    throw e;
  } finally {
    gate.dispose();
  }
}

const NANO_FIRST_CHUNK_MS = 38000;
const NANO_WARM_TIMEOUT_MS = 120000;
let baseEntry = null; // { promise, ctrl, settled, startedAt }

function warmBaseSession() {
  if (baseEntry || !("LanguageModel" in self)) return baseEntry;
  const ctrl = new AbortController();
  const startedAt = Date.now();
  const entry = { ctrl, settled: false, promise: null, startedAt };
  const warmTimer = setTimeout(() => {
    if (!entry.settled) {
      if (baseEntry === entry) baseEntry = null;
      try { ctrl.abort(new BridgeError("timeout", "On-device model warm-up timed out.")); } catch {}
    }
  }, NANO_WARM_TIMEOUT_MS);
  console.log("Hypa Nano: warming base LanguageModel session...");
  entry.promise = self.LanguageModel.create({ ...ON_DEVICE, signal: ctrl.signal })
    .then(s => {
      clearTimeout(warmTimer);
      entry.settled = true;
      console.log("Hypa Nano: base session ready in " + (Date.now() - startedAt) + " ms");
      return s;
    })
    .catch(err => {
      clearTimeout(warmTimer);
      if (baseEntry === entry) baseEntry = null;
      console.warn("Hypa Nano: base session failed:", err?.name || err?.message || err);
      throw err;
    });
  // Prevent unhandled rejection when warming in the background before any caller awaits it.
  entry.promise.catch(() => {});
  baseEntry = entry;
  return entry;
}

function withTimeoutSignal(parentSignal, ms) {
  const ctrl = new AbortController();
  let timedOut = false;
  const onParent = () => ctrl.abort(parentSignal.reason);
  if (parentSignal) {
    if (parentSignal.aborted) ctrl.abort(parentSignal.reason);
    else parentSignal.addEventListener("abort", onParent, { once: true });
  }
  const expire = () => {
    timedOut = true;
    ctrl.abort(new BridgeError("timeout", "On-device model timed out."));
  };
  let timer = setTimeout(expire, ms);
  return {
    signal: ctrl.signal,
    didTimeout: () => timedOut,
    restart: () => { clearTimeout(timer); timer = setTimeout(expire, ms); },
    dispose: () => {
      clearTimeout(timer);
      if (parentSignal) parentSignal.removeEventListener("abort", onParent);
    },
  };
}

async function waitForModel(operation, signal) {
  let onAbort;
  const stopped = new Promise((_, reject) => {
    onAbort = () => reject(signal.reason);
    if (signal.aborted) onAbort();
    else signal.addEventListener("abort", onAbort, { once: true });
  });
  try {
    return await Promise.race([stopped, operation]);
  } finally {
    signal.removeEventListener("abort", onAbort);
  }
}

async function acquireSession(signal) {
  const entry = baseEntry || warmBaseSession();
  const t0 = Date.now();
  const base = await waitForModel(entry.promise, signal);
  if (base && typeof base.clone === "function") {
    try {
      const cloned = await waitForModel(base.clone({ signal }), signal);
      if (signal.aborted) { cloned.destroy(); throw signal.reason; }
      console.log("Hypa Nano: session cloned in " + (Date.now() - t0) + " ms");
      return cloned;
    } catch (e) {
      if (signal.aborted) throw e;
      // Only clear if this exact entry is still the cached base.
      if (baseEntry === entry) baseEntry = null;
      try { base.destroy(); } catch {}
    }
  }
  const fresh = await waitForModel(self.LanguageModel.create({ ...ON_DEVICE, signal }), signal);
  if (signal.aborted) { fresh.destroy(); throw signal.reason; }
  return fresh;
}

async function generateNativeNano(prompt, parentSignal) {
  const status = await nanoStatus();
  if (status !== "available") throw new BridgeError("unavailable", "On-device model is " + status + ".");
  const gate = withTimeoutSignal(parentSignal, NANO_FIRST_CHUNK_MS);
  let session = null;
  try {
    session = await acquireSession(gate.signal);
    const text = await waitForModel(session.prompt(prompt, { signal: gate.signal }), gate.signal);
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
    session = await acquireSession(gate.signal);
    const stream = session.promptStreaming(prompt, { signal: gate.signal })[Symbol.asyncIterator]();
    for (;;) {
      const { value: chunk, done } = await waitForModel(stream.next(), gate.signal);
      if (done) break;
      const text = typeof chunk === "string" ? chunk : "";
      if (text) {
        gate.restart();
        emitted++;
        emit(text);
      }
    }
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

async function nanoDownload(args, { emit, signal }) {
  const session = await self.LanguageModel.create({
    ...ON_DEVICE,
    signal,
    monitor: monitor => monitor.addEventListener("downloadprogress", event => emit(event.loaded)),
  });
  session.destroy();
  return nanoStatus();
}

export function call(method, args, ctx) {
  switch (method) {
    case "nanoStatus": return nanoStatus();
    case "nanoDownload": return nanoDownload(args, ctx);
    case "generate": return generateNativeNano(args.prompt, ctx.signal);
    case "stream": return streamNativeNano(args.prompt, ctx.emit, ctx.signal);
    default: throw new BridgeError("bad_request", "Unknown on-device method " + method + ".");
  }
}
