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
    return await waitForModel(self.LanguageModel.availability(ON_DEVICE), gate.signal);
  } catch (e) {
    if (gate.didTimeout()) return "unavailable";
    throw e;
  } finally {
    gate.dispose();
  }
}

const NANO_FIRST_CHUNK_MS = 20000;
let baseEntry = null; // { promise, ctrl, settled }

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
  if (!baseEntry) {
    const ctrl = new AbortController();
    const entry = { ctrl, settled: false, promise: null };
    entry.promise = self.LanguageModel.create({ ...ON_DEVICE, signal: ctrl.signal })
      .then(s => { entry.settled = true; return s; })
      .catch(err => {
        if (baseEntry === entry) baseEntry = null;
        throw err;
      });
    baseEntry = entry;
  }
  const entry = baseEntry;
  let base;
  try {
    base = await waitForModel(entry.promise, signal);
  } catch (e) {
    // If this entry is still pending (stalled creation), abort & evict it so the next call can retry cleanly.
    if (baseEntry === entry && !entry.settled) {
      baseEntry = null;
      try { entry.ctrl.abort(e); } catch {}
    }
    throw e;
  }
  if (base && typeof base.clone === "function") {
    try {
      const cloned = await waitForModel(base.clone({ signal }), signal);
      if (signal.aborted) { cloned.destroy(); throw signal.reason; }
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
