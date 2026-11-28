// Loads the bridge as an ES module and answers its Firebase CDN imports with fake-firebase.mjs.
import { register } from "node:module";
register("./hooks.mjs", import.meta.url);
