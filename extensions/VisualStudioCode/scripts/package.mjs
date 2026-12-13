import { parseArgs } from "node:util";
import { createVSIX } from "@vscode/vsce";
import { publishHost, runtimeIds } from "./publish.mjs";

const { values: { target } } = parseArgs({ options: { target: { type: "string" } } });
if (!runtimeIds.has(target)) {
    throw new Error(`Use --target with one of ${[...runtimeIds.keys()].join(", ")}.`);
}

// Always publish for this target, even if bin/ already contains a development host.
publishHost(runtimeIds.get(target));
await createVSIX({
    target,
    dependencies: false,
    baseContentUrl: "https://github.com/assimalign/cohesion/blob/main/extensions/VisualStudioCode",
});
