// Deviates from the repo MSBuild rule per design decision. Only this extension uses npm.
import { build } from "esbuild";

const debug = process.argv.includes("--debug");
const options = { bundle: true, target: "es2022", sourcemap: debug };
await build({
    ...options,
    entryPoints: ["src/extension.ts"],
    outfile: "dist/extension.js",
    platform: "node",
    minify: !debug,
    keepNames: true,
    external: ["vscode"]
});
await build({
    ...options,
    entryPoints: ["src/web/main.ts", "src/web/main.css"],
    outdir: "dist",
    entryNames: "web",
    platform: "browser"
});
