import { isAbsolute } from "node:path";
import * as vscode from "vscode";
import { documentSelector, languageClient } from "./language/client";
import { Editors } from "./query/editors";
import type { RowPage, ToolDescriptor, ToolNode, TreeChanged } from "./host/protocol";
import { RpcClient } from "./host/rpc";
import { Session } from "./session";
import { droppedFilePaths } from "./tree/drop";
import { Branches, item } from "./tree/tree";
import { Views } from "./views/views";

type HostState = "idle" | "starting" | "active" | "failed";

let shell: Shell | undefined;

export function activate(context: vscode.ExtensionContext) {
    shell = new Shell(context);
    // Let the Electron suite inspect the actual tree and result models without
    // shipping test commands or exposing the host to other extensions.
    if (context.extensionMode === vscode.ExtensionMode.Test) {
        return shell;
    }
}

export function deactivate(): Promise<void> | undefined {
    return shell?.stop();
}

class Shell implements vscode.TreeDataProvider<ToolNode> {
    private readonly changed = new vscode.EventEmitter<ToolNode | undefined>();
    readonly onDidChangeTreeData = this.changed.event;
    readonly tree: vscode.TreeView<ToolNode>;
    readonly dropController: vscode.TreeDragAndDropController<ToolNode> = {
        dragMimeTypes: [],
        dropMimeTypes: ["text/uri-list", "files"],
        handleDrop: (node, data, token) => this.drop(node, data, token)
    };
    readonly views: Views;
    private readonly editors: Editors;
    private readonly output = vscode.window.createOutputChannel("Cohesion", { log: true });
    private client?: RpcClient;
    private language?: ReturnType<typeof languageClient>;
    private session?: Session;
    private branches?: Branches;
    private tools: ToolDescriptor[] = [];
    private starting?: Promise<void>;
    private hostState: HostState = "idle";
    private hasFailed = false;
    private stopped = false;

    constructor(private readonly context: vscode.ExtensionContext) {
        this.tree = vscode.window.createTreeView("cohesion.tree", {
            treeDataProvider: this, dragAndDropController: this.dropController
        });
        this.editors = new Editors(context, (method, params) => this.client?.notify(method, params));
        this.views = new Views(context, {
            rows: async request => {
                if (!this.session) {
                    throw new Error("Cohesion is disconnected.");
                }
                return this.session.client.request<RowPage>("cohesion/panel/rows", request);
            },
            close: id => this.session?.client.closePanel(id)
        });
        const command = vscode.commands.registerCommand;
        const open = (document: vscode.TextDocument) => {
            if (vscode.languages.match(documentSelector, document)) {
                void this.start();
            }
        };
        context.subscriptions.push(
            vscode.workspace.onDidOpenTextDocument(open),
            this.tree, this.output, this.changed,
            this.tree.onDidChangeSelection(event => this.views.details(event.selection[0], this.branches?.modelIcon(event.selection[0]))),
            this.tree.onDidCollapseElement(event => this.branches?.collapse(event.element, node => this.changed.fire(node))),
            this.tree.onDidChangeVisibility(event => {
                if (event.visible && !this.client) {
                    void this.start();
                }
            }),
            command("cohesion.start", () => this.start()),
            command("cohesion.restart", () => this.start(true)),
            command("cohesion.refresh", () => this.refresh()),
            command("cohesion.switchTool", () => this.switchTool()),
            command("cohesion.runAction", node => this.action(node, false)),
            command("cohesion.defaultAction", node => this.action(node, true)),
            command("cohesion.runQuery", (uri?: vscode.Uri) => {
                const session = this.session;
                const run = this.editors.capture(uri);
                if (session && run) {
                    return session.run(() => session.query(run));
                }
            })
        );
        vscode.workspace.textDocuments.forEach(open);
    }

    get hostDiagnostics() {
        return { state: this.hostState, stderr: this.client?.stderrTail ?? [] } as const;
    }

    getTreeItem(node: ToolNode): vscode.TreeItem {
        const { label, description, icon, contextValue, expandable } = item(node);
        return {
            id: JSON.stringify([this.branches?.toolId, node.id]),
            label, description, contextValue, iconPath: new vscode.ThemeIcon(icon),
            collapsibleState: expandable ? vscode.TreeItemCollapsibleState.Collapsed : vscode.TreeItemCollapsibleState.None
        };
    }

    getParent(node: ToolNode) {
        return this.branches?.getParent(node);
    }

    async getChildren(parent?: ToolNode): Promise<ToolNode[]> {
        if (!this.client || this.starting) {
            await this.start();
        }
        const branches = this.branches;
        if (!branches) {
            return [];
        }
        try {
            const description = parent?.description;
            const properties = parent?.properties;
            const children = await branches.getChildren(parent);
            if (this.branches !== branches) {
                return [];
            }
            if (parent && branches.find(parent.id) === parent) {
                if (description !== parent.description) {
                    this.changed.fire(parent);
                }
                if (this.tree.selection[0] === parent && (description !== parent.description || properties !== parent.properties)) {
                    this.views.details(parent, this.branches?.modelIcon(parent));
                }
            }
            return children;
        } catch (error) {
            if (this.branches === branches) {
                void vscode.window.showErrorMessage(String(error));
            }
            return [];
        }
    }

    private action(node: ToolNode, useDefault: boolean) {
        const session = this.session;
        const branches = this.branches;
        if (session && branches && node && branches.find(node.id) === node) {
            return session.run(() => session.choose(branches.toolId, node, useDefault));
        }
    }

    private async drop(node: ToolNode | undefined, data: vscode.DataTransfer, token: vscode.CancellationToken): Promise<void> {
        const session = this.session;
        const branches = this.branches;
        const action = node?.actions.find(candidate => candidate.acceptsFiles);
        if (session && branches && node && action && branches.find(node.id) === node && !token.isCancellationRequested) {
            await session.run(async () => {
                const paths = await droppedFilePaths(data);
                if (paths.length && !token.isCancellationRequested && this.branches === branches && branches.find(node.id) === node) {
                    await session.drop(branches.toolId, node, action, paths);
                }
            });
        }
    }

    private refresh(change?: TreeChanged): void {
        const tree = this.branches;
        if (tree) {
            tree.refresh(change ?? { toolId: tree.toolId, nodeId: null }, node => this.changed.fire(node));
        }
    }

    private async switchTool(): Promise<void> {
        const session = this.session;
        const choice = await vscode.window.showQuickPick(this.tools.map(tool => ({ label: tool.title, tool })));
        if (choice && session && session === this.session) {
            this.select(session.client, choice.tool);
        }
    }

    private select(client: RpcClient, tool: ToolDescriptor): void {
        this.views.details();
        this.tree.title = tool.title;
        this.branches = new Branches(tool.id, params => client.request("cohesion/tree/children", params),
            params => client.request("cohesion/tree/branch", params));
        this.changed.fire(undefined);
    }

    private state(value: HostState): void {
        this.hostState = value;
        void vscode.commands.executeCommand("setContext", "cohesion.state", value);
        void vscode.commands.executeCommand("setContext", "cohesion.multipleTools", this.tools.length > 1);
    }

    private start(restart = false): Promise<void> {
        if (this.starting) {
            return this.starting;
        }
        if (this.stopped || ((this.client || this.hasFailed) && !restart)) {
            return Promise.resolve();
        }
        this.starting = this.connect().finally(() => { this.starting = undefined; });
        return this.starting;
    }

    private async connect(): Promise<void> {
        const previous = this.client;
        this.session = undefined;
        this.tools = [];
        this.branches = undefined;
        this.hasFailed = false;
        this.state("starting");
        this.editors.clear();
        this.views.clear();
        await this.stopLanguage();
        await previous?.stop();
        if (this.stopped) {
            return;
        }
        const config = vscode.workspace.getConfiguration("cohesion");
        const override = this.context.extensionMode === vscode.ExtensionMode.Development
            && vscode.workspace.isTrusted && config.get<string>("hostPath");
        const host = "bin/Assimalign.Cohesion.Ide.Host" + (process.platform === "win32" ? ".exe" : "");
        try {
            if (override && !isAbsolute(override)) {
                throw new Error("cohesion.hostPath must be an absolute path.");
            }
            const client: RpcClient = RpcClient.start(override || this.context.asAbsolutePath(host), {
                stderr: line => { if (!this.stopped) this.output.appendLine(line); },
                disconnected: reason => {
                    if (client === this.client && !this.stopped) {
                        this.failed(reason);
                    }
                },
                changed: change => {
                    if (client === this.client) {
                        this.refresh(change);
                    }
                }
            });
            this.client = client;
            const result = await client.initialize(this.context.extension.packageJSON.version, config.get("toolSettings", {}));
            if (this.stopped) {
                return;
            }
            if (result.languageServer) {
                this.language = languageClient(result.languageServer, this.output);
                try {
                    await this.language.start();
                } catch (error) {
                    this.output.appendLine("Language server startup failed. " + String(error));
                }
                if (this.stopped || this.hasFailed) {
                    return;
                }
            }
            this.tools = result.tools;
            this.session = new Session(client, this.views, this.editors,
                () => this.session?.client === client && !this.stopped,
                change => this.refresh(change),
                (tool, id) => this.branches?.toolId === tool ? this.branches.find(id)?.label : undefined);
            this.state("active");
            if (this.tools.length) {
                this.select(client, this.tools[0]);
            }
        } catch (error) {
            if (!this.stopped && !this.hasFailed) {
                this.failed(error instanceof Error ? error.message : String(error));
            }
        }
    }

    private failed(reason: string): void {
        this.hasFailed = true;
        void this.stopLanguage();
        void this.client?.stop();
        this.editors.clear();
        this.views.details();
        this.session = undefined;
        this.tools = [];
        this.branches = undefined;
        this.state("failed");
        this.changed.fire(undefined);
        this.output.appendLine(reason.split("\n")[0]);
        void vscode.window.showErrorMessage(reason, "Restart", "Show Output").then(choice => {
            if (choice === "Restart" && this.hasFailed) {
                void this.start(true);
            } else if (choice === "Show Output") {
                this.output.show();
            }
        });
    }

    private async stopLanguage(): Promise<void> {
        const language = this.language;
        this.language = undefined;
        try {
            await language?.dispose();
        } catch (error) {
            if (!this.stopped) {
                this.output.appendLine(String(error));
            }
        }
    }

    async stop(): Promise<void> {
        this.stopped = true;
        this.editors.clear();
        await this.stopLanguage();
        await this.client?.stop();
    }
}
