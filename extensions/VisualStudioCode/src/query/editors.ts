import { homedir } from "node:os";
import * as vscode from "vscode";
import type { OpenDocumentView, QueryRequest, ToolPanel } from "../host/protocol";
import { Documents, languages, Locations, queryName, queryRequest, type Target, type DocumentNotification } from "./query";

const unbound = "Open a query from the Cohesion sidebar to choose its target.";

export class Editors implements vscode.CodeLensProvider {
    private readonly documents: Documents;
    private readonly diagnostics = vscode.languages.createDiagnosticCollection("Cohesion");
    private readonly changed = new vscode.EventEmitter<void>();
    readonly onDidChangeCodeLenses = this.changed.event;
    private readonly runs = new WeakMap<Target, Locations>();
    private counter = 0;

    constructor(context: vscode.ExtensionContext, notify: DocumentNotification) {
        this.documents = new Documents(notify);
        context.subscriptions.push(
            this.changed, this.diagnostics, vscode.languages.registerCodeLensProvider(languages, this),
            vscode.workspace.onDidChangeTextDocument(event => {
                if (event.contentChanges.length) {
                    this.diagnostics.delete(event.document.uri);
                }
            }),
            vscode.languages.onDidChangeDiagnostics(event => {
                // Either Run Query or the debounced parser can finish first.
                for (const uri of event.uris) {
                    const run = this.diagnostics.get(uri);
                    if (run?.length) {
                        const remaining = this.withoutSyntaxDuplicates(uri, run);
                        if (remaining.length !== run.length) {
                            this.diagnostics.set(uri, remaining);
                        }
                    }
                }
            }),
            vscode.workspace.onDidCloseTextDocument(doc => {
                this.documents.close(doc.uri.toString());
                this.diagnostics.delete(doc.uri);
            }),
            vscode.workspace.onDidSaveTextDocument(doc => {
                // Saving a named untitled editor opens the corresponding file. Save As
                // to an unrelated path carries no source URI, so never guess by content.
                if (!doc.isUntitled) {
                    this.move(doc.uri.with({ scheme: "untitled" }), doc.uri);
                }
            }),
            vscode.workspace.onDidRenameFiles(event => {
                for (const file of event.files) {
                    this.move(file.oldUri, file.newUri);
                }
            })
        );
    }

    private move(from: vscode.Uri, to: vscode.Uri): void {
        if (this.documents.get(from.toString())) {
            this.documents.move(from.toString(), to.toString());
            this.diagnostics.set(to, this.diagnostics.get(from));
            this.diagnostics.delete(from);
            this.changed.fire();
        }
    }

    clear(): void {
        this.documents.clear();
        this.diagnostics.clear();
        this.changed.fire();
    }

    provideCodeLenses(document: vscode.TextDocument): vscode.CodeLens[] {
        const range = new vscode.Range(0, 0, 0, 0);
        const target = this.documents.get(document.uri.toString());
        if (!target) {
            return [new vscode.CodeLens(range, { command: "cohesion.tree.focus", title: unbound })];
        }
        return [
            new vscode.CodeLens(range, { command: "cohesion.runQuery", title: "$(play) Run", arguments: [document.uri] }),
            new vscode.CodeLens(range, { command: "", title: target.label })
        ];
    }

    async open(toolId: string, view: OpenDocumentView, label: string, current: () => boolean): Promise<void> {
        const { language, targetNodeId, initialText } = view;
        // VS Code uses this path as the default destination for Save. Avoid
        // reusing existing files or adopting an unrelated unsaved document.
        const folder = vscode.workspace.workspaceFolders?.[0]?.uri ?? vscode.Uri.file(homedir());
        let uri: vscode.Uri;
        do {
            const file = vscode.Uri.joinPath(folder, queryName(label, language, ++this.counter));
            uri = file.with({ scheme: "untitled" });
            try {
                await vscode.workspace.fs.stat(file);
            } catch (error) {
                if (!(error instanceof vscode.FileSystemError && error.code === "FileNotFound")) {
                    throw error;
                }
                if (!vscode.workspace.textDocuments.some(doc => doc.uri.toString() === uri.toString())) {
                    break;
                }
            }
        } while (current());
        if (!current()) {
            return;
        }

        let document = await vscode.workspace.openTextDocument(uri);
        const id = "cohesion-" + language;
        if (languages.includes(id) && document.languageId !== id) {
            document = await vscode.languages.setTextDocumentLanguage(document, id);
        }
        const editor = await vscode.window.showTextDocument(document, { preview: false });
        if (initialText) {
            await editor.edit(edit => edit.insert(new vscode.Position(0, 0), initialText));
        }
        if (current()) {
            this.documents.bind(document.uri.toString(), { toolId, language, targetNodeId, label });
            this.changed.fire();
        }
    }

    capture(uri?: vscode.Uri): QueryRun | undefined {
        let editor = vscode.window.activeTextEditor;
        if (uri && editor?.document.uri.toString() !== uri.toString()) {
            editor = vscode.window.visibleTextEditors.find(item => item.document.uri.toString() === uri.toString());
        }
        if (!editor || !languages.includes(editor.document.languageId)) {
            return;
        }
        const { document, selection } = editor;
        const target = this.documents.get(document.uri.toString());
        if (!target) {
            void vscode.window.showInformationMessage(unbound);
            return;
        }
        this.diagnostics.delete(document.uri);
        const query = queryRequest(target, document.getText(),
            document.offsetAt(selection.start), document.offsetAt(selection.end));
        const locations = new Locations(query.text);
        this.runs.set(target, locations);
        return { source: { target, locations }, query };
    }

    report(panel: ToolPanel, { target, locations }: QuerySource): void {
        const source = this.documents.source(target);
        if (source && this.runs.get(target) === locations) {
            const uri = vscode.Uri.parse(source);
            const run = locations.diagnostics(panel).map(message => {
                const severity = message.severity === "error" ? vscode.DiagnosticSeverity.Error : vscode.DiagnosticSeverity.Warning;
                const diagnostic = new vscode.Diagnostic(toRange(message.range), message.text, severity);
                diagnostic.source = "Cohesion";
                return diagnostic;
            });
            this.diagnostics.set(uri, this.withoutSyntaxDuplicates(uri, run));
        }
    }

    private withoutSyntaxDuplicates(uri: vscode.Uri, run: readonly vscode.Diagnostic[]): vscode.Diagnostic[] {
        const syntax = vscode.languages.getDiagnostics(uri).filter(item => item.source === "Cohesion Language Server");
        return run.filter(item => !syntax.some(error => item.range.isEqual(error.range) &&
            (item.message === error.message || item.message === error.code + " " + error.message)));
    }

    async navigate(target: Target, range: ReturnType<Locations["range"]>): Promise<void> {
        const source = this.documents.source(target);
        if (range && source) {
            await vscode.window.showTextDocument(vscode.Uri.parse(source), { selection: toRange(range) });
        }
    }
}

export interface QueryRun {
    query: QueryRequest;
    source: QuerySource;
}

export interface QuerySource {
    target: Target;
    locations: Locations;
}

function toRange({ start, end }: NonNullable<ReturnType<Locations["range"]>>): vscode.Range {
    return new vscode.Range(start.line, start.character, end.line, end.character);
}
