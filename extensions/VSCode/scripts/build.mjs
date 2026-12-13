// Deviates from the repo MSBuild rule per design decision. Only this extension uses npm.
import { build } from "esbuild";

const options = { bundle: true, target: "es2022", sourcemap: process.argv.includes("--debug") };
await build({
    ...options,
    entryPoints: ["src/extension.ts"],
    outfile: "dist/extension.js",
    platform: "node",
    external: ["vscode"]
});
await build({
    ...options,
    entryPoints: ["src/web/main.ts", "src/web/main.css"],
    outdir: "dist",
    entryNames: "web",
    platform: "browser"
});
