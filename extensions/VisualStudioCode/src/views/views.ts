import { randomBytes } from "node:crypto";
import { homedir } from "node:os";
import * as vscode from "vscode";
import { pickHostFile, pickHostFiles } from "../files";
import { validate } from "./forms";
import type { FormView, PanelRows, RowPage, ToolNode, ToolPanel } from "../host/protocol";
import { Results, type PanelActions } from "./results";
import type { Request, Update } from "../web/messages";

interface Callbacks {
    rows(request: PanelRows): Promise<RowPage>;
    close(panelId: string): void;
}

function post(webview: vscode.Webview | undefined, update: Update): void {
    void webview?.postMessage(update);
}

export class Views {
    private readonly results = new Results();
    private readonly forms = new Set<vscode.WebviewPanel>();
    private readonly resources: vscode.Uri;
    private detailsView?: vscode.WebviewView;
    private resultsView?: vscode.WebviewView;
    private node?: ToolNode;
    private modelIcon?: string;

    constructor(context: vscode.ExtensionContext, private readonly callbacks: Callbacks) {
        this.resources = vscode.Uri.joinPath(context.extensionUri, "dist");
        context.subscriptions.push(
            vscode.window.registerWebviewViewProvider("cohesion.details", {
                resolveWebviewView: view => {
                    this.detailsView = view;
                    view.onDidDispose(() => this.detailsView = undefined);
                    this.initialize(view.webview, message => {
                        if (message.type === "ready") {
                            this.details(this.node, this.modelIcon);
                        }
                    });
                }
            }),
            vscode.window.registerWebviewViewProvider("cohesion.results", {
                resolveWebviewView: view => {
                    this.resultsView = view;
                    view.onDidDispose(() => this.resultsView = undefined);
                    this.initialize(view.webview, message => this.onResult(message));
                }
            }),
            { dispose: () => this.clear() }
        );
    }

    private initialize(webview: vscode.Webview, receive: (message: Request) => void): void {
        webview.options = { enableScripts: true, localResourceRoots: [this.resources] };
        webview.onDidReceiveMessage(message => {
            if (message && typeof message.type === "string") {
                receive(message);
            }
        });
        const nonce = randomBytes(18).toString("base64");
        const uri = (file: string) => webview.asWebviewUri(vscode.Uri.joinPath(this.resources, file));
        webview.html = `<!DOCTYPE html>
<html lang="en">
<head>
    <meta charset="UTF-8">
    <meta http-equiv="Content-Security-Policy" content="default-src 'none'; base-uri 'none'; form-action 'none'; style-src 'nonce-${nonce}'; script-src 'nonce-${nonce}'">
    <link nonce="${nonce}" rel="stylesheet" href="${uri("web.css")}">
    <script defer nonce="${nonce}" src="${uri("web.js")}"></script>
</head>
<body><main></main></body>
</html>`;
    }

    details(node?: ToolNode, modelIcon?: string): void {
        this.modelIcon = modelIcon;
        this.node = node;
        post(this.detailsView?.webview, { type: "details", node, modelIcon });
    }

    get tabs(): readonly ToolPanel[] {
        return this.results.tabs.map(({ title, panel }) => ({ ...panel, title }));
    }

    async show(panel: ToolPanel, actions: PanelActions): Promise<void> {
        this.results.show(panel, actions);
        if (this.resultsView) {
            this.resultsView.show(true);
            this.render();
        } else {
            await vscode.commands.executeCommand("cohesion.results.focus", { preserveFocus: true });
        }
    }

    clear(): void {
        for (const form of this.forms) {
            form.dispose();
        }
        this.details();
        this.results.clear();
        this.render();
    }

    private render(): void {
        const tab = this.results.selected;
        post(this.resultsView?.webview, {
            type: "results",
            tabs: this.results.tabs.map(({ key, title, panel }) => ({ key, title, modelIcon: panel.modelIcon })),
            selected: tab?.key,
            views: tab?.panel.views.map(view => {
                if (view.kind === "form") {
                    return { kind: view.kind, title: view.title };
                }
                if (view.kind === "table") {
                    return { ...view, expired: this.results.isExpired(view) };
                }
                if (view.kind === "messages") {
                    return {
                        kind: view.kind,
                        items: view.items.map(item => ({
                            ...item, location: item.range && tab.actions.location?.(item.range)
                        }))
                    };
                }
                return view;
            }) ?? []
        });
    }

    private async onResult(message: Request): Promise<void> {
        if (message.type === "ready") {
            this.render();
            return;
        }
        if (!("key" in message)) {
            return;
        }
        const tab = this.results.tabs.find(item => item.key === message.key);
        if (!tab) {
            return;
        }
        if (message.type === "select") {
            this.results.selected = tab;
            this.render();
            return;
        }
        if (message.type === "close") {
            this.results.close(tab);
            this.callbacks.close(tab.panel.id);
            this.render();
            return;
        }
        if (tab !== this.results.selected || !("index" in message)) {
            return;
        }
        const view = tab.panel.views[message.index];
        if (message.type === "form" && view?.kind === "form") {
            await tab.actions.form(view);
        } else if (message.type === "node" && view?.kind === "node") {
            tab.actions.node?.(view);
        } else if (message.type === "navigate" && view?.kind === "messages") {
            const range = view.items[message.item]?.range;
            if (range) {
                tab.actions.navigate?.(range);
            }
        } else if (message.type === "more" && view?.kind === "table") {
            const { key, index, offset } = message;
            const result = await this.results.more(tab, view, offset, this.callbacks.rows);
            if (result && tab === this.results.selected) {
                post(this.resultsView?.webview, { type: "page", key, index, offset, ...result });
            }
        }
    }

    private fileLocation() {
        return {
            remoteName: vscode.env.remoteName,
            workspaceFolder: vscode.workspace.workspaceFolders?.[0]?.uri,
            showError: (message: string) => { void vscode.window.showErrorMessage(message); }
        };
    }

    pickFile(suggestedName?: string): Promise<string | undefined> {
        return pickHostFile({
            ...this.fileLocation(),
            homeFolder: () => vscode.Uri.file(homedir()),
            joinPath: vscode.Uri.joinPath,
            open: async () => (await vscode.window.showOpenDialog({ canSelectMany: false }))?.[0],
            save: defaultUri => vscode.window.showSaveDialog({ defaultUri })
        }, suggestedName);
    }

    pickFiles(): Promise<string[] | undefined> {
        return pickHostFiles(() => vscode.window.showOpenDialog({ canSelectMany: true }), this.fileLocation());
    }

    form(form: FormView, submit: (args: Record<string, unknown>, signal: AbortSignal) => Promise<void>): Promise<void> {
        const panel = vscode.window.createWebviewPanel("cohesion.form", form.title,
            vscode.ViewColumn.Active, { retainContextWhenHidden: true });
        this.forms.add(panel);
        const lifetime = new AbortController();
        let busy = false;
        const closed = new Promise<void>(resolve => panel.onDidDispose(() => {
            lifetime.abort();
            this.forms.delete(panel);
            resolve();
        }));
        this.initialize(panel.webview, async message => {
            if (message.type === "ready") {
                const fields = form.fields.map(field =>
                    field.kind === "password" ? { ...field, defaultValue: undefined } : field);
                post(panel.webview, { type: "form", form: { ...form, fields } });
            } else if (message.type === "cancel") {
                panel.dispose();
            } else if (message.type === "browse" && form.fields[message.index]?.kind === "filePath") {
                const path = await this.pickFile();
                if (path && !lifetime.signal.aborted) {
                    post(panel.webview, { type: "path", index: message.index, path });
                }
            } else if (message.type === "submit" && !busy && Array.isArray(message.values)) {
                const result = validate(form.fields, message.values);
                if ("error" in result) {
                    post(panel.webview, { type: "validation", ...result });
                    return;
                }
                busy = true;
                try {
                    await submit(result.args, lifetime.signal);
                    panel.dispose();
                } catch (error) {
                    if (!lifetime.signal.aborted) {
                        const text = error instanceof Error ? error.message : String(error);
                        post(panel.webview, { type: "validation", error: text });
                    }
                } finally {
                    busy = false;
                }
            }
        });
        return closed;
    }
}
