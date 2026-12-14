import { execFileSync } from "node:child_process";
import { copyFileSync, mkdirSync, rmSync } from "node:fs";
import { join, resolve } from "node:path";
import { pathToFileURL } from "node:url";

export const runtimeIds = new Map([
    ["win32-x64", "win-x64"],
    ["win32-arm64", "win-arm64"],
    ["linux-x64", "linux-x64"],
    ["linux-arm64", "linux-arm64"],
    ["darwin-x64", "osx-x64"],
    ["darwin-arm64", "osx-arm64"],
]);

export function publishHost(rid) {
    if (![...runtimeIds.values()].includes(rid)) {
        throw new Error(`Expected one of ${[...runtimeIds.values()].join(", ")}.`);
    }

    const host = "Assimalign.Cohesion.Ide.Host";
    const project = process.env.COHESION_IDE_HOST_PROJECT ?? `../../tooling/Ide/${host}/src/${host}.csproj`;
    // Isolate each RID's restore and intermediate files from ordinary solution builds.
    const artifacts = resolve("../../_out/ide/vscode", rid);
    const output = join(artifacts, "host");
    execFileSync("dotnet", [
        "publish", project, "-c", "Release", "-r", rid,
        "--artifacts-path", artifacts, "--output", output,
    ], { stdio: "inherit" });

    const windows = rid.startsWith("win-");
    const binary = windows ? `${host}.exe` : host;
    mkdirSync("bin", { recursive: true });
    rmSync(join("bin", windows ? host : `${host}.exe`), { force: true });
    copyFileSync(join(output, binary), join("bin", binary));
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
    publishHost(process.argv[2] ?? runtimeIds.get(`${process.platform}-${process.arch}`));
}
