import { copyFileSync } from "node:fs";
import { parseArgs } from "node:util";
import { createVSIX } from "@vscode/vsce";
import { publishHost, runtimeIds } from "./publish.mjs";

const { values: { target } } = parseArgs({ options: { target: { type: "string" } } });
if (!runtimeIds.has(target)) {
    throw new Error(`Use --target with one of ${[...runtimeIds.keys()].join(", ")}.`);
}
const version = process.env.COHESION_MARKETPLACE_VERSION || undefined;
if (version && !/^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/.test(version)) {
    throw new Error("COHESION_MARKETPLACE_VERSION must be a numeric MAJOR.MINOR.PATCH.");
}

// Always publish for this target, even if bin/ already contains a development host.
publishHost(runtimeIds.get(target));
copyFileSync("../../assets/branding/nuget/cohesion-nuget-mono-light-128.png", "bin/cohesion.png");
await createVSIX({
    target,
    version,
    updatePackageJson: false,
    preRelease: true,
    dependencies: false,
    baseContentUrl: "https://github.com/assimalign/cohesion/blob/main/extensions/VisualStudioCode",
});
