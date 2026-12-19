import { execFileSync, spawn } from "node:child_process";
import { once } from "node:events";
import { existsSync } from "node:fs";
import { cp, mkdir, mkdtemp, readdir, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { createInterface } from "node:readline";
import { setTimeout as delay } from "node:timers/promises";
import { downloadAndUnzipVSCode, runTests } from "@vscode/test-electron";
import { TimeoutError } from "@vscode/test-electron/out/request.js";

const networkErrorCodes = new Set([
    "EAI_AGAIN", "ECONNABORTED", "ECONNREFUSED", "ECONNRESET", "EHOSTUNREACH", "ENETDOWN",
    "ENETUNREACH", "ENOTFOUND", "ERR_SOCKET_TIMEOUT", "ETIMEDOUT"
]);

async function downloadVSCode(version) {
    for (let attempt = 1; ; attempt++) {
        try {
            return await downloadAndUnzipVSCode({ version, timeout: 60_000 });
        } catch (error) {
            if (attempt === 3 || !(error instanceof TimeoutError || networkErrorCodes.has(error?.code))) {
                throw error;
            }
            console.warn(`VS Code ${version} download attempt ${attempt} failed. Retrying in ${attempt} s.`, error);
            await delay(attempt * 1000);
        }
    }
}

const windows = process.platform === "win32";
// Windows resolves the known profile folder independently of HOME. Only run
// the real host there with a disposable CI account.
if (windows && (process.env.GITHUB_ACTIONS !== "true" || existsSync(join(process.env.USERPROFILE, ".cohesion")))) {
    throw new Error("Run the Windows integration test on a fresh GitHub Actions runner.");
}

function buildFixture(directory, name) {
    const project = resolve(directory, name);
    execFileSync("dotnet", ["build", join(project, name + ".csproj"), "-c", "Release"], { stdio: "inherit" });
    return join(project, "bin", "Release", "net11.0", name + (windows ? ".exe" : ""));
}

const sqlFixture = buildFixture("../../resources/Database/Assimalign.Cohesion.Database.Testing/fixtures",
    "Assimalign.Cohesion.Database.SampleHost");
const blobFixture = buildFixture("../../tooling/Ide/Assimalign.Cohesion.Ide.Database/fixtures",
    "Assimalign.Cohesion.Ide.Database.BlobFixture");
const webFixture = buildFixture("../../tooling/Ide/Assimalign.Cohesion.Ide.Web/fixtures",
    "Assimalign.Cohesion.Ide.Web.WebFixture");
process.loadEnvFile(new URL("./vscode-test.env", import.meta.url));
const vscodeExecutablePath = await downloadVSCode(process.env.VSCODE_TEST_VERSION);
const extensionDevelopmentPath = process.env.COHESION_VSCODE_EXTENSION_PATH ?? process.cwd();
if (process.env.COHESION_VSCODE_EXTENSION_PATH) {
    // VS Code scopes its API to the extension directory. The file-picker mocks must
    // see the same vscode.window as the bundle in the unpacked CI preview.
    await cp("out/tests", join(extensionDevelopmentPath, "out/tests"), { recursive: true });
}
const home = await mkdtemp(join(tmpdir(), "cohesion-vscode-"));
const workspace = join(home, "workspace");
await mkdir(workspace);
const profile = join(home, "profile");
await mkdir(join(profile, "User"), { recursive: true });
const env = windows ? { HOME: home } : { HOME: home, USERPROFILE: home };
function startFixture(executable, args) {
    const child = spawn(executable, args, {
        cwd: resolve(executable, ".."), stdio: ["pipe", "pipe", "inherit"],
        env: { ...process.env, ...env, COHESION_ENVIRONMENT: "Local" }
    });
    return { child, closed: once(child, "close"), lines: createInterface({ input: child.stdout }) };
}

const sample = startFixture(sqlFixture, ["--Sample:TestHandshake=true", "--Sample:DataPath=" + join(home, "data")]);
const blobs = startFixture(blobFixture, [join(home, "blobs")]);
const web = startFixture(webFixture, []);

async function ready() {
    for await (const line of sample.lines) {
        if (line.startsWith("READY|")) {
            if (!/^READY\|\d+\|\|$/.test(line)) {
                throw new Error("SampleHost provisioning failed.");
            }
            const run = join(windows ? process.env.USERPROFILE : home, ".cohesion", "run");
            for (let attempt = 0; attempt < 100; attempt++) {
                const folders = await readdir(run, { withFileTypes: true }).catch(error => {
                    if (error.code !== "ENOENT") throw error;
                    return [];
                });
                if (folders.some(folder => folder.isDirectory() && folder.name.startsWith(sample.child.pid + "-") &&
                    existsSync(join(run, folder.name, "manifest.json")) && existsSync(join(run, folder.name, "database.json")))) {
                    return;
                }
                await delay(100);
            }
            throw new Error("Missing SampleHost development files.");
        }
    }
    throw new Error("SampleHost exited before READY.");
}

async function webReady() {
    for await (const line of web.lines) {
        if (line === "READY") return;
    }
    throw new Error("Web fixture exited before READY.");
}

async function blobPort() {
    for await (const line of blobs.lines) {
        const match = /^READY\|(\d+)$/.exec(line);
        if (match) {
            return Number(match[1]);
        }
    }
    throw new Error("Blob fixture exited before READY.");
}

async function stopFixture({ child, lines, closed }) {
    lines.close();
    child.stdin.end("STOP\n");
    const kill = setTimeout(() => child.kill("SIGKILL"), 10000);
    try {
        await closed;
    } finally {
        clearTimeout(kill);
    }
}

try {
    // Close the iterator even if the child is unresponsive.
    const timeout = setTimeout(() => {
        sample.lines.close();
        blobs.lines.close();
        web.lines.close();
    }, 45000);
    let port;
    try {
        [port] = await Promise.all([blobPort(), ready(), webReady()]);
    } finally {
        clearTimeout(timeout);
    }
    await writeFile(join(profile, "User", "settings.json"), JSON.stringify({
        "workbench.startupEditor": "none", "chat.disableAIFeatures": true,
        "cohesion.toolSettings": {
            "cohesion.database": {
                connections: [{ name: "Blob fixture", endpoint: "127.0.0.1:" + port, model: "Blob", database: "uploads" }]
            }
        }
    }));
    await runTests({
        vscodeExecutablePath,
        extensionDevelopmentPath,
        extensionTestsPath: join(extensionDevelopmentPath, "out/tests/electron.js"),
        extensionTestsEnv: { ...env, SAMPLE_PID: String(sample.child.pid) },
        launchArgs: [
            workspace, "--disable-extensions", "--disable-gpu", "--disable-telemetry",
            "--user-data-dir=" + profile, "--extensions-dir=" + join(home, "extensions"),
            // Avoid blocking on Keychain prompts in CI. https://releases.electronjs.org/pr/53790
            ...(process.platform === "darwin" ? ["--use-mock-keychain"] : [])
        ]
    });
} finally {
    try {
        await Promise.all([stopFixture(sample), stopFixture(blobs), stopFixture(web)]);
    } finally {
        await rm(home, { recursive: true, force: true, maxRetries: 5 });
    }
}
