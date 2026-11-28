import { fileURLToPath } from "node:url";
import { resolve } from "node:path";
import { build } from "esbuild";

const tools = fileURLToPath(new URL(".", import.meta.url));
const source = resolve(tools, "../../Assets/WebGLTemplates/Hypa/firebase-bridge.js");
const output = resolve(process.argv[2] ?? resolve(tools, "../../Builds/Web"));

await build({
  entryPoints: [source],
  outfile: resolve(output, "firebase-bridge.js"),
  nodePaths: [resolve(tools, "node_modules")],
  bundle: true,
  format: "esm",
  platform: "browser",
  minify: true,
  legalComments: "eof",
});
