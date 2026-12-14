import { spawn } from "node:child_process";
import type { EventEmitter } from "node:events";
import { createInterface } from "node:readline";
import type { Readable, Writable } from "node:stream";
import { frame, FrameReader } from "./framing";
import { contractVersion, RpcError } from "./protocol";
import type { InitializeRequest, InitializeResult, ProgressNotification, TreeChanged } from "./protocol";

interface HostProcess extends EventEmitter {
    stdin: Writable;
    stdout: Readable;
    stderr: Readable;
    kill(signal: NodeJS.Signals): boolean;
}

interface HostEvents {
    stderr(line: string): void;
    disconnected(reason: string): void;
    changed(change: TreeChanged): void;
}

interface Pending {
    resolve(result: unknown): void;
    reject(error: Error): void;
    progress?(update: ProgressNotification): void;
}

interface Envelope {
    jsonrpc: string;
    id?: number;
    method?: string;
    params?: unknown;
    result?: unknown;
    error?: { code: number; message: string };
}

export function isCancellation(error: unknown): boolean {
    return error instanceof RpcError && error.code === -32800;
}

export class RpcClient {
    private nextId = 0;
    private readonly pending = new Map<number, Pending>();
    private readonly stderrLines: string[] = [];
    private readonly closed: Promise<void>;
    private stopping?: Promise<void>;
    private failure?: Error;

    static start(path: string, events: HostEvents): RpcClient {
        return new RpcClient(spawn(path, [], { windowsHide: true }), events);
    }

    constructor(private readonly host: HostProcess, private readonly events: HostEvents) {
        const lines = createInterface({ input: host.stderr, crlfDelay: Infinity });
        lines.on("line", line => {
            this.stderrLines.push(line);
            if (this.stderrLines.length > 50) {
                this.stderrLines.shift();
            }
            events.stderr(line);
        });

        let cause: string | undefined;
        const fail = (error: unknown) => {
            cause ??= error instanceof Error ? error.message : String(error);
            host.kill("SIGKILL");
        };
        host.on("error", (error: Error) => { cause ??= error.message; });
        host.stdin.on("error", fail);
        lines.on("error", fail);
        host.stdout.on("error", fail);
        const reader = new FrameReader();
        host.stdout.on("data", (chunk: Buffer) => {
            try {
                for (const message of reader.read(chunk)) {
                    this.dispatch(message);
                }
            } catch (error) {
                fail(error);
            }
        });
        host.stdout.once("end", () => {
            try {
                reader.end();
                if (!this.stopping) {
                    // A peer that closed stdout can no longer respond.
                    host.kill("SIGKILL");
                }
            } catch (error) {
                fail(error);
            }
        });

        // The process can exit before stderr drains. Only close guarantees the final line.
        this.closed = new Promise(resolve => {
            host.once("close", (code, signal) => {
                const reason = cause ?? `Cohesion host exited (${signal ?? code}).`;
                this.failure = new Error([reason, ...this.stderrLines].join("\n"));
                for (const call of this.pending.values()) {
                    call.reject(this.failure);
                }
                this.pending.clear();
                resolve();
                if (!this.stopping) {
                    events.disconnected(this.failure.message);
                }
            });
        });
    }

    get stderrTail(): readonly string[] {
        return this.stderrLines.slice();
    }

    async initialize(clientVersion: string, settings: Record<string, unknown>): Promise<InitializeResult> {
        const params: InitializeRequest = { contractVersion, clientName: "VS Code", clientVersion, settings };
        const result = await this.request<InitializeResult>("cohesion/initialize", params);
        if (result?.contractVersion !== contractVersion) {
            throw new Error(`Incompatible Cohesion host. Expected contract version ${contractVersion}.`);
        }
        return result;
    }

    async request<T>(method: string, params: unknown, signal?: AbortSignal,
        progress?: (update: ProgressNotification) => void, cancelAndWait?: AbortSignal): Promise<T> {
        if (this.failure) {
            throw this.failure;
        }
        if (this.stopping || signal?.aborted || cancelAndWait?.aborted) {
            throw new RpcError(-32800, "Cancelled.");
        }
        const id = ++this.nextId;
        const packet = frame({ jsonrpc: "2.0", id, method, params });
        let cancellationSent = false;
        const sendCancel = () => {
            if (!cancellationSent) {
                cancellationSent = true;
                this.notify("$/cancelRequest", { id });
            }
        };
        const cancelOnHost = () => {
            if (this.pending.has(id)) {
                sendCancel();
            }
        };
        const cancel = () => {
            const call = this.pending.get(id);
            if (call) {
                this.pending.delete(id);
                call.reject(new RpcError(-32800, "Cancelled."));
                sendCancel();
            }
        };

        try {
            return await new Promise<T>((resolve, reject) => {
                this.pending.set(id, { resolve: value => resolve(value as T), reject, progress });
                signal?.addEventListener("abort", cancel);
                cancelAndWait?.addEventListener("abort", cancelOnHost);
                // One write per frame keeps cancellation behind the complete request.
                this.host.stdin.write(packet);
            });
        } finally {
            this.pending.delete(id);
            signal?.removeEventListener("abort", cancel);
            cancelAndWait?.removeEventListener("abort", cancelOnHost);
        }
    }

    private dispatch(value: unknown): void {
        const message = value as Envelope;
        if (message?.jsonrpc !== "2.0") {
            throw new Error("Invalid Cohesion JSON-RPC envelope.");
        }
        if (message.method !== undefined) {
            if (message.method === "cohesion/tree/changed") {
                this.events.changed(message.params as TreeChanged);
            } else if (message.method === "cohesion/progress") {
                const update = message.params as ProgressNotification;
                this.pending.get(update.id)?.progress?.(update);
            }
            return;
        }
        if (typeof message.id !== "number" || !Number.isSafeInteger(message.id)) {
            throw new Error("Invalid Cohesion response id.");
        }
        const call = this.pending.get(message.id);
        if (!call) {
            return; // A cancelled request can still receive its reply.
        }
        this.pending.delete(message.id);
        if (message.error) {
            call.reject(new RpcError(message.error.code, message.error.message));
        } else if ("result" in message) {
            call.resolve(message.result);
        } else {
            call.reject(new Error("Missing Cohesion response result."));
        }
    }

    notify(method: string, params?: unknown): void {
        if (!this.failure) {
            this.host.stdin.write(frame({ jsonrpc: "2.0", method, params }));
        }
    }

    closePanel(panelId: string): void {
        if (!this.stopping) {
            this.notify("cohesion/panel/close", { panelId });
        }
    }

    stop(): Promise<void> {
        return this.stopping ??= this.shutdown();
    }

    private async shutdown(): Promise<void> {
        if (this.failure) {
            return;
        }
        const timer = setTimeout(() => this.host.kill("SIGKILL"), 3000);
        try {
            try {
                await this.request("cohesion/shutdown", undefined);
            } catch {
                // The host still accepts exit after refusing initialization.
            }
            this.notify("cohesion/exit");
            await this.closed;
        } finally {
            clearTimeout(timer);
        }
    }
}
