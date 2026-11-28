import { readFile } from "node:fs/promises";

export async function resolve(specifier, context, next) {
  if (specifier.startsWith("https://www.gstatic.com/firebasejs/")) {
    return { url: new URL("./fake-firebase.mjs", import.meta.url).href, shortCircuit: true };
  }
  return next(specifier, context);
}

export async function load(url, context, next) {
  // firebase-bridge.js is an ES module with a .js name outside any "type": "module" package
  if (url.includes("/firebase-bridge.js")) {
    return { format: "module", source: await readFile(new URL(url.split("?")[0])), shortCircuit: true };
  }
  return next(url, context);
}
