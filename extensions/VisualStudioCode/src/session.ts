import * as vscode from "vscode";
import { withCommandProgress, type ReportProgress } from "./commandProgress";
import type { Editors, QueryRun, QuerySource } from "./query/editors";
import type {
    ChoiceView, FileTransferView, FormView, OpenDocumentView, PanelOpen, ToolAction, ToolCommand,
    ToolCommandResult, ToolNode, ToolPanel, TreeChanged
} from "./host/protocol";
import { isCancellation, type RpcClient } from "./host/rpc";
import { actions, icon } from "./tree/tree";
import type { Views } from "./views/views";

interface Origin {
    toolId: string;
    nodeId: string;
}

// Bind callbacks and any follow-up requests to the client that produced them.
// A dialog or file picker can outlive a restart.
export class Session {
    constructor(
        readonly client: RpcClient,
        private readonly views: Views,
        private readonly editors: Editors,
        private readonly current: () => boolean,
        private readonly refresh: (change: TreeChanged) => void,
        private readonly label: (toolId: string, id: string) => string | undefined
    ) {}

    async run(action: () => Promise<void>): Promise<void> {
        if (this.current()) {
            try {
                await action();
            } catch (error) {
                if (this.current() && !isCancellation(error)) {
                    void vscode.window.showErrorMessage(String(error));
                }
            }
        }
    }

    private withProgress<T>(title: string, work: (report: ReportProgress, signal: AbortSignal) => Thenable<T>,
        cancel = new AbortController()): Thenable<T> {
        return vscode.window.withProgress({
            location: vscode.ProgressLocation.Notification, title, cancellable: true
        }, async (progress, token) => {
            const subscription = token.onCancellationRequested(() => cancel.abort());
            if (token.isCancellationRequested) {
                cancel.abort();
            }
            let previous = 0;
            try {
                return await work(({ completed, total, text }) => {
                    const percent = total ? Math.min(100, completed * 100 / total) : undefined;
                    const increment = percent === undefined ? undefined : percent - previous;
                    previous = percent ?? 0;
                    const count = total === undefined ? String(completed) : `${completed} / ${total}`;
                    progress.report({ message: [text, count].filter(Boolean).join(" "), increment });
                }, cancel.signal);
            } finally {
                subscription.dispose();
            }
        });
    }

    private request<T>(title: string, method: string, params: unknown, signal?: AbortSignal): Thenable<T> {
        return this.withProgress(title, (report, cancel) => this.client.request<T>(method, params,
            signal ? AbortSignal.any([signal, cancel]) : cancel, report));
    }

    private requestCommand(title: string, command: ToolCommand, signal?: AbortSignal): Promise<ToolCommandResult> {
        return withCommandProgress(
            (report, cancelAndWait) => this.client.request<ToolCommandResult>(
                "cohesion/command/invoke", command, signal, report, cancelAndWait),
            (work, cancel) => { void this.withProgress(title, work, cancel); }
        );
    }

    async choose(toolId: string, node: ToolNode, useDefault: boolean): Promise<void> {
        const action = useDefault ? node.actions.find(a => a.isDefault)
            : (await vscode.window.showQuickPick(actions(node).map(action => ({
                label: action.title,
                iconPath: new vscode.ThemeIcon(icon(action.icon)),
                description: action.isDefault ? "Default" : undefined,
                action
            })), { title: node.label, placeHolder: "Run Action..." }))?.action;
        if (action && this.current()) {
            await this.invoke({ toolId, nodeId: node.id }, action);
        }
    }

    private async invoke(origin: Origin, action: ToolAction): Promise<void> {
        if (action.invokesCommand) {
            await this.command(action.title, { ...origin, commandId: action.id, arguments: {} });
        } else {
            const params: PanelOpen = { ...origin, actionId: action.id };
            const panel = await this.request<ToolPanel>(action.title, "cohesion/panel/open", params);
            await this.present(origin, panel);
        }
    }

    async drop(toolId: string, node: ToolNode, action: ToolAction, paths: string[]): Promise<void> {
        await this.command(action.title, { toolId, nodeId: node.id, commandId: action.id, arguments: { paths } });
    }

    async query({ query, source }: QueryRun): Promise<void> {
        const panel = await this.request<ToolPanel>("Run Query", "cohesion/query/execute", query);
        if (this.current()) {
            const { toolId, targetNodeId } = source.target;
            this.editors.report(panel, source);
            await this.present({ toolId, nodeId: targetNodeId }, panel, undefined, source);
        }
    }

    private open(toolId: string, view: OpenDocumentView) {
        const label = this.label(toolId, view.targetNodeId) ?? "Query";
        return this.editors.open(toolId, view, label, this.current);
    }

    private async command(title: string, command: ToolCommand & Origin, signal?: AbortSignal,
        singleTransfer = false): Promise<ToolCommandResult> {
        const result = singleTransfer
            ? await this.request<ToolCommandResult>(title, "cohesion/command/invoke", command, signal)
            : await this.requestCommand(title, command, signal);
        if (this.current() && !signal?.aborted) {
            const { message, changedNodes, openDocument, panel } = result;
            const { toolId, nodeId } = command;
            for (const id of changedNodes ?? []) {
                this.refresh({ toolId, nodeId: id });
            }
            if (message?.severity === "error") {
                if (!panel) {
                    throw new Error(message.text);
                }
                void vscode.window.showErrorMessage(message.text);
            } else if (message?.severity === "warning") {
                void vscode.window.showWarningMessage(message.text);
            } else if (message) {
                void vscode.window.showInformationMessage(message.text);
            }
            if (openDocument) {
                await this.open(toolId, openDocument);
            }
            if (panel) {
                await this.present({ toolId, nodeId }, panel, command, undefined, signal);
            }
        }
        return result;
    }

    private async form(origin: Origin, panelId: string, form: FormView, standalone: boolean): Promise<void> {
        let replaced = false;
        await this.views.form(form, async (args, signal) => {
            const command = { ...origin, panelId, commandId: form.commandId, arguments: args };
            const result = await this.command(form.title, command, signal);
            replaced = result.panel?.id === panelId;
        });
        if (standalone && !replaced) {
            this.client.closePanel(panelId);
        }
    }

    private followUp(origin: Origin, panelId: string, commandId: string, command: ToolCommand | undefined,
        args: Record<string, unknown>): ToolCommand & Origin {
        return { ...origin, panelId: command ? command.panelId : panelId, commandId,
            arguments: { ...command?.arguments, ...args } };
    }

    private async transfer(origin: Origin, panelId: string, view: FileTransferView, command?: ToolCommand,
        signal?: AbortSignal): Promise<void> {
        const upload = view.direction === "upload";
        if (upload && view.multiple) {
            const paths = await this.views.pickFiles();
            if (paths && this.current() && !signal?.aborted) {
                await this.command("Upload files", this.followUp(origin, panelId, view.commandId, command, { paths }), signal);
            }
            return;
        }
        const path = await this.views.pickFile(upload ? undefined : view.suggestedFileName);
        if (path && this.current() && !signal?.aborted) {
            await this.command(upload ? "Upload" : "Download",
                this.followUp(origin, panelId, view.commandId, command, { path }), signal, true);
        }
    }

    private async ask(origin: Origin, panel: ToolPanel, view: ChoiceView, command?: ToolCommand,
        signal?: AbortSignal): Promise<void> {
        const label = await vscode.window.showWarningMessage(view.message, { modal: true }, ...view.choices.map(choice => choice.label));
        const choice = view.choices.find(item => item.label === label);
        if (choice && this.current() && !signal?.aborted) {
            await this.command(panel.title,
                this.followUp(origin, panel.id, view.commandId, command, { [view.field]: choice.value }), signal);
        }
    }

    private async present(origin: Origin, panel: ToolPanel, command?: ToolCommand, source?: QuerySource,
        signal?: AbortSignal): Promise<void> {
        if (!this.current() || signal?.aborted) {
            return;
        }
        if (panel.views.length === 1 && panel.views[0].kind === "form") {
            return this.form(origin, panel.id, panel.views[0], true);
        }
        let display = false;
        for (const view of panel.views) {
            if (!this.current() || signal?.aborted) {
                return;
            }
            if (view.kind === "openDocument") {
                await this.open(origin.toolId, view);
            } else if (view.kind === "fileTransfer") {
                await this.transfer(origin, panel.id, view, command, signal);
            } else if (view.kind === "choice") {
                await this.ask(origin, panel, view, command, signal);
            } else {
                display = true;
            }
        }
        if (display && this.current() && !signal?.aborted) {
            await this.views.show(panel, {
                form: form => this.run(() => this.form(origin, panel.id, form, false)),
                node: node => this.run(() => this.choose(origin.toolId, node, false)),
                location: range => source?.locations.label(range),
                navigate: range => source && this.run(() =>
                    this.editors.navigate(source.target, source.locations.range(range)))
            });
        }
    }
}
