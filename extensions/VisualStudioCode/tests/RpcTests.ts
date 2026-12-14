import * as assert from "node:assert/strict";
import { EventEmitter, once } from "node:events";
import { PassThrough } from "node:stream";
import { test } from "node:test";
import { setImmediate } from "node:timers/promises";
import { frame, FrameReader } from "../src/host/framing";
import type { ProgressNotification, ToolCommandResult, TreeChanged } from "../src/host/protocol";
import { isCancellation, RpcClient } from "../src/host/rpc";

class Peer extends EventEmitter {
    readonly stdin = new PassThrough();
    readonly stdout = new PassThrough();
    readonly stderr = new PassThrough();
    readonly requests: unknown[] = [];
    readonly changes: TreeChanged[] = [];
    readonly lines: string[] = [];
    readonly crashes: string[] = [];
    readonly client = new RpcClient(this, {
        changed: change => this.changes.push(change),
        stderr: line => this.lines.push(line),
        disconnected: reason => this.crashes.push(reason)
    });

    constructor() {
        super();
        const reader = new FrameReader();
        this.stdin.on("data", chunk => this.requests.push(...reader.read(chunk)));
    }

    send(message: object): void {
        this.stdout.write(frame({ jsonrpc: "2.0", ...message }));
    }

    kill(signal: NodeJS.Signals): boolean {
        return this.emit("close", null, signal);
    }
}

test("Initialize_WithSettings_ShouldNegotiateAndWaitForShutdownReplyBeforeExit", async () => {
    const peer = new Peer();
    const settings = { sample: { key: "café" } };
    const result = { contractVersion: 1, hostVersion: "1", tools: [] };

    const starting = peer.client.initialize("0.1.0", settings);
    peer.send({ id: 1, result });
    assert.deepEqual(await starting, result);
    const stopping = peer.client.stop();
    assert.equal(peer.client.stop(), stopping);
    assert.deepEqual(peer.requests, [
        {
            jsonrpc: "2.0", id: 1, method: "cohesion/initialize",
            params: { contractVersion: 1, clientName: "VS Code", clientVersion: "0.1.0", settings }
        },
        { jsonrpc: "2.0", id: 2, method: "cohesion/shutdown" }
    ]);

    peer.send({ id: 2, result: null });
    await setImmediate();
    peer.emit("close", 0);
    await stopping;

    assert.deepEqual(peer.requests[2], { jsonrpc: "2.0", method: "cohesion/exit" });
    assert.deepEqual(peer.crashes, []);
});

test("Initialize_UnexpectedContractVersion_ShouldRejectSession", async () => {
    const peer = new Peer();
    const starting = peer.client.initialize("0.1.0", {});
    peer.send({ id: 1, result: { contractVersion: 2, hostVersion: "1", tools: [] } });

    await assert.rejects(starting, /contract version 1/);
});

test("Dispatch_ReversedReplies_ShouldMatchIdsAndRouteNotifications", async () => {
    const peer = new Peer();
    const progress: ProgressNotification[] = [];
    const change = { toolId: "sample", nodeId: null };
    const update = { id: 2, completed: 7, total: 9 };
    const first = peer.client.request("cohesion/tree/children", { toolId: "sample" });
    const second = peer.client.request("cohesion/command/invoke", {}, undefined, event => progress.push(event));

    peer.send({ method: "cohesion/tree/changed", params: change });
    peer.send({ method: "cohesion/progress", params: update });
    peer.send({ id: 2, result: { changedNodes: ["parent"] } });
    peer.send({ method: "cohesion/progress", params: update });
    peer.send({ id: 1, error: { code: -32005, message: "Unknown node" } });

    await assert.rejects(first, { code: -32005, message: "Unknown node" });
    assert.deepEqual(await second, { changedNodes: ["parent"] });
    assert.deepEqual(peer.changes, [change]);
    assert.deepEqual(progress, [update]);
});

test("Cancel_PendingQuery_ShouldIgnoreLateReplyAndPreserveNextRequest", async () => {
    const peer = new Peer();
    const controller = new AbortController();
    const query = peer.client.request("cohesion/query/execute", {}, controller.signal);

    controller.abort();
    await assert.rejects(query, isCancellation);
    await assert.rejects(peer.client.request("cohesion/query/execute", {}, controller.signal), isCancellation);
    const page = peer.client.request("cohesion/panel/rows", {});
    peer.send({ id: 1, result: "late" });
    peer.send({ id: 2, result: "page" });
    assert.equal(await page, "page");
    peer.client.closePanel("panel");

    assert.deepEqual(peer.requests, [
        { jsonrpc: "2.0", id: 1, method: "cohesion/query/execute", params: {} },
        { jsonrpc: "2.0", method: "$/cancelRequest", params: { id: 1 } },
        { jsonrpc: "2.0", id: 2, method: "cohesion/panel/rows", params: {} },
        { jsonrpc: "2.0", method: "cohesion/panel/close", params: { panelId: "panel" } }
    ]);
});

test("Cancel_FileBatch_ShouldPreserveCompletionMessageAndRefreshedPanel", async () => {
    const peer = new Peer();
    const progress = new AbortController();
    const lifetime = new AbortController();
    const response = peer.client.request<ToolCommandResult>("cohesion/command/invoke", {}, lifetime.signal,
        undefined, progress.signal);
    const result: ToolCommandResult = {
        panel: { id: "list", title: "Files", views: [] },
        message: { severity: "warning", text: "Cancelled after 1 of 3 blobs." }
    };

    progress.abort();
    assert.deepEqual(peer.requests.at(-1), { jsonrpc: "2.0", method: "$/cancelRequest", params: { id: 1 } });
    peer.send({ id: 1, result });

    assert.deepEqual(await response, result);
});

test("Disconnect_WithStderr_ShouldRejectAllCallsWithFinalFiftyLines", async () => {
    const peer = new Peer();
    const lines = Array.from({ length: 55 }, (_, i) => "diagnostic " + i);
    const first = peer.client.request("cohesion/tree/children", {});
    const second = peer.client.request("cohesion/panel/open", {});

    peer.emit("exit", 1);
    peer.stderr.end(lines.join("\r\n"));
    await once(peer.stderr, "end");
    peer.emit("close", 1);

    const message = ["Cohesion host exited (1).", ...lines.slice(-50)].join("\n");
    assert.deepEqual(peer.lines, lines);
    assert.deepEqual(peer.crashes, [message]);
    await assert.rejects(first, { message });
    await assert.rejects(second, { message });
    await assert.rejects(peer.client.initialize("0.1.0", {}), { message });
});

test("Stop_SilentPeer_ShouldKillAfterThreeSeconds", async context => {
    context.mock.timers.enable({ apis: ["setTimeout"] });
    const peer = new Peer();
    const killed = context.mock.method(peer, "kill");

    const stopping = peer.client.stop();
    context.mock.timers.tick(2999);
    assert.equal(killed.mock.callCount(), 0);
    context.mock.timers.tick(1);
    await stopping;

    assert.deepEqual(killed.mock.calls[0].arguments, ["SIGKILL"]);
    assert.deepEqual(peer.crashes, []);
});
