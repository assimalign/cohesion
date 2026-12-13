import { execFileSync, spawn } from "node:child_process";
import { once } from "node:events";
import { existsSync } from "node:fs";
import { mkdir, mkdtemp, readdir, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { createInterface } from "node:readline";
import { setTimeout as delay } from "node:timers/promises";
import { downloadAndUnzipVSCode, runTests } from "@vscode/test-electron";

const windows = process.platform === "win32";
// Windows resolves the known profile folder independently of HOME. Only run
// the real host there with a disposable CI account.
if (windows && (process.env.GITHUB_ACTIONS !== "true" || existsSync(join(process.env.USERPROFILE, ".cohesion")))) {
    throw new Error("Run the Windows integration test on a fresh GitHub Actions runner.");
}

const name = "Assimalign.Cohesion.Database.SampleHost";
const project = resolve("../../resources/Database/Assimalign.Cohesion.Database.Testing/fixtures", name);
execFileSync("dotnet", ["build", join(project, name + ".csproj"), "-c", "Release"], { stdio: "inherit" });
const bin = join(project, "bin", "Release", "net11.0");
const vscodeExecutablePath = await downloadAndUnzipVSCode(process.env.VSCODE_TEST_VERSION ?? "1.150.0");
const home = await mkdtemp(join(tmpdir(), "cohesion-vscode-"));
const workspace = join(home, "workspace");
await mkdir(workspace);
const profile = join(home, "profile");
await mkdir(join(profile, "User"), { recursive: true });
await writeFile(join(profile, "User", "settings.json"), JSON.stringify({
    "workbench.startupEditor": "none", "chat.disableAIFeatures": true
}));
const env = windows ? { HOME: home } : { HOME: home, USERPROFILE: home };
const sample = spawn(join(bin, name + (windows ? ".exe" : "")),
    ["--Sample:TestHandshake=true", "--Sample:DataPath=" + join(home, "data")], {
        cwd: bin, stdio: ["pipe", "pipe", "inherit"],
        env: { ...process.env, ...env, COHESION_ENVIRONMENT: "Local" }
    });
const closed = once(sample, "close");
const lines = createInterface({ input: sample.stdout });
async function ready() {
    for await (const line of lines) {
        if (line.startsWith("READY|")) {
            if (!/^READY\|\d+\|\|$/.test(line)) {
                throw new Error("SampleHost provisioning failed.");
            }
            const run = join(windows ? process.env.USERPROFILE : home, ".cohesion", "run");
            for (let attempt = 0; attempt < 100; attempt++) {
                const files = await readdir(run).catch(error => {
                    if (error.code !== "ENOENT") throw error;
                    return [];
                });
                if (files.some(file => file.startsWith(sample.pid + "-") && file.endsWith(".json"))) {
                    return;
                }
                await delay(100);
            }
            throw new Error("Missing SampleHost connection file.");
        }
    }
    throw new Error("SampleHost exited before READY.");
}

try {
    // Close the iterator even if the child is unresponsive.
    const timeout = setTimeout(() => lines.close(), 45000);
    try {
        await ready();
    } finally {
        clearTimeout(timeout);
    }
    await runTests({
        vscodeExecutablePath,
        extensionDevelopmentPath: process.cwd(),
        extensionTestsPath: resolve("out/tests/electron.js"),
        extensionTestsEnv: { ...env, SAMPLE_PID: String(sample.pid) },
        launchArgs: [workspace, "--disable-extensions", "--disable-gpu", "--disable-telemetry",
            "--user-data-dir=" + profile, "--extensions-dir=" + join(home, "extensions")]
    });
} finally {
    lines.close();
    sample.stdin.end("STOP\n");
    const kill = setTimeout(() => sample.kill("SIGKILL"), 10000);
    try {
        await closed;
    } finally {
        clearTimeout(kill);
        await rm(home, { recursive: true, force: true, maxRetries: 5 });
    }
}
