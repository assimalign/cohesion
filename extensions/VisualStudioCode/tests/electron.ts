import * as assert from "node:assert/strict";
import { setTimeout as delay } from "node:timers/promises";
import * as vscode from "vscode";
import type { activate } from "../src/extension";
import { checkBlobUploads } from "./blobUpload";

const execute = vscode.commands.executeCommand;

async function step<T>(name: string, work: () => PromiseLike<T>, timeoutMs = 60_000): Promise<T> {
    console.log(`STEP ${name}`);
    let timer: NodeJS.Timeout | undefined;
    const deadline = new Promise<never>((_, reject) => {
        timer = setTimeout(() => reject(new Error(`Timed out after ${timeoutMs / 1000} s in step "${name}".`)), timeoutMs);
    });
    try {
        return await Promise.race([work(), deadline]);
    } finally {
        clearTimeout(timer);
    }
}

export async function run(): Promise<void> {
    let activatedShell: ReturnType<typeof activate>;
    try {
        const extension = vscode.extensions.getExtension<ReturnType<typeof activate>>("assimalign.cohesion-vscode");
        assert.ok(extension);
        const shell = await step("activate Cohesion extension", () => extension.activate(), 120_000);
        activatedShell = shell;
        assert.ok(extension.isActive && shell);
        await step("cohesion.tree.focus", () => execute("cohesion.tree.focus"));
        const roots = await step("getChildren (Database roots)", () => shell.getChildren());
        assert.equal(shell.tree.title, "Database");
        assert.deepEqual(roots.map(node => node.label), ["Running locally", "Connections"]);
        const programs = await step("getChildren (Running locally)", () => shell.getChildren(roots[0]));
        const sample = programs.find(node => node.description === "PID " + process.env.SAMPLE_PID);
        assert.ok(sample);
        const [engine] = await step("getChildren (SampleHost)", () => shell.getChildren(sample));
        assert.equal(engine.label, "sample-sql");
        const [database] = await step("getChildren (sample-sql)", () => shell.getChildren(engine));
        assert.equal(database.label, "sample");
        const before = vscode.window.activeTextEditor;
        await step("tree.reveal (expand sample)", () => shell.tree.reveal(database, { select: true, expand: true }));
        assert.equal(vscode.window.activeTextEditor, before);
        console.log("PASS Activate_WithSampleHost_ShouldDiscoverDatabase");

        await step("expand SampleHost orders and read its Columns folder", async () => {
            const [schema] = await shell.getChildren(database);
            assert.equal(schema.label, "dbo");
            const tables = (await shell.getChildren(schema)).find(node => node.label === "Tables");
            assert.ok(tables);
            const orders = (await shell.getChildren(tables)).find(node => node.label === "orders");
            assert.ok(orders?.hasChildren);
            await shell.tree.reveal(orders, { expand: true });
            const columns = (await shell.getChildren(orders)).find(node => node.label === "Columns");
            assert.ok(columns?.hasChildren);
            assert.equal(columns.description, "2");
            const fields = await shell.getChildren(columns);
            assert.equal(fields.length, 2);
            assert.equal(fields[0].icon, "column.key");
            assert.deepEqual(fields[0].properties?.[0], { name: "Position", value: "1" });
        });
        console.log("PASS Expand_SampleTable_ShouldShowColumns");

        await step("open the default SQL editor", () => execute("cohesion.defaultAction", database));
        const editor = vscode.window.activeTextEditor;
        assert.ok(editor);
        assert.ok(editor.document.isUntitled);
        assert.ok(editor.document.fileName.endsWith("sample 1.csql"));
        assert.equal(editor.document.languageId, "cohesion-sql");
        const lenses = (uri: vscode.Uri) => execute<vscode.CodeLens[]>("vscode.executeCodeLensProvider", uri);
        const bound = await step("load CodeLens for the bound document", () => lenses(editor.document.uri));
        assert.ok(bound.some(lens => lens.range.start.line === 0 && lens.command?.command === "cohesion.runQuery"));
        assert.ok(bound.some(lens => lens.command?.title === database.label));
        const document = editor.document;
        const replace = async (text: string) => {
            const end = document.positionAt(document.getText().length);
            assert.ok(await editor.edit(edit => edit.replace(new vscode.Range(new vscode.Position(0, 0), end), text)));
        };
        const complete = async (text: string, offset: number) => {
            await replace(text);
            const result = await execute<vscode.CompletionList>("vscode.executeCompletionItemProvider",
                document.uri, document.positionAt(offset));
            return result.items.map(item => (typeof item.label === "string" ? item.label : item.label.label).toLowerCase());
        };
        await step("complete a table in the bound SQL editor", async () => {
            const from = "SELECT * FROM ";
            assert.ok((await complete(from, from.length)).includes("orders"));
        });
        console.log("PASS Completion_AfterFrom_ShouldOfferOrders");

        await step("complete columns before the alias declaration", async () => {
            const columns = await complete("SELECT o. FROM orders o", "SELECT o.".length);
            assert.ok(columns.includes("id") && columns.includes("item"), columns.join(", "));
        });
        console.log("PASS Completion_AfterAlias_ShouldOfferOrderColumns");

        await step("request semantic tokens for a bound SQL document", async () => {
            await replace("SELECT item FROM orders");
            const legend = await execute<vscode.SemanticTokensLegend>("vscode.provideDocumentSemanticTokensLegend", document.uri);
            const { data } = await execute<vscode.SemanticTokens>("vscode.provideDocumentSemanticTokens", document.uri);
            const colors = new Map<string, string>();
            let column = 0;
            for (let i = 0; i < data.length; i += 5) {
                assert.equal(data[i], 0);
                column += data[i + 1];
                colors.set(document.getText().slice(column, column + data[i + 2]), legend.tokenTypes[data[i + 3]]);
            }
            assert.equal(colors.get("SELECT"), "keyword");
            assert.equal(colors.get("orders"), "type");
            assert.equal(colors.get("item"), "property");
        });
        console.log("PASS SemanticTokens_BoundSql_ShouldClassifyKeywordTableAndColumn");

        const syntax = (uri = document.uri) => vscode.languages.getDiagnostics(uri)
            .filter(problem => problem.source === "Cohesion Language Server");
        const waitForSyntax = async (expected?: vscode.Range, uri = document.uri) => {
            const ready = () => expected ? syntax(uri).length === 1 && syntax(uri)[0].range.isEqual(expected) : !syntax(uri).length;
            const deadline = Date.now() + 10_000;
            while (!ready() && Date.now() < deadline) {
                await delay(50);
            }
            assert.ok(ready(), JSON.stringify(syntax(uri)));
        };
        await step("check syntax diagnostics and clearing after edits", async () => {
            await replace("SELECT * FROM;");
            await waitForSyntax(new vscode.Range(0, 13, 0, 14));
            const [problem] = syntax();
            assert.equal(problem.severity, vscode.DiagnosticSeverity.Error);
            assert.ok(problem.range.isEqual(new vscode.Range(0, 13, 0, 14)), problem.message);
            await replace("SELECT * FROM orders;");
            await waitForSyntax();
        });
        console.log("PASS Diagnostics_InvalidSql_ShouldUnderlineMissingTableAndClearAfterFix");

        await step("hover over the orders table", async () => {
            const hovers = await execute<vscode.Hover[]>("vscode.executeHoverProvider",
                document.uri, document.positionAt(document.getText().indexOf("orders") + 1));
            const content = hovers.flatMap(hover => hover.contents)
                .map(value => typeof value === "string" ? value : value.value).join(" ");
            assert.match(content, /\bid\b/i);
            assert.match(content, /\bitem\b/i);
            await replace("");
        });
        console.log("PASS Hover_Orders_ShouldDescribeColumns");

        const sql = "SELECT 42 AS answer, 'x' AS label";
        assert.ok(await step("insert the SELECT query",
            () => editor.edit(edit => edit.insert(new vscode.Position(0, 0), sql))));
        await step("run the full SQL document", () => execute("cohesion.runQuery"));
        const [panel] = shell.views.tabs;
        const table = panel.views.find(view => view.kind === "table");
        assert.ok(table);
        assert.deepEqual(table.columns.map(column => column.name), ["answer", "label"]);
        assert.deepEqual(table.rows, [["42", "x"]]);
        console.log("PASS RunQuery_BoundDocument_ShouldReturnTable");

        await step("show the SQL editor for selection tests", () => vscode.window.showTextDocument(editor.document));
        assert.ok(await step("insert the invalid query",
            () => editor.edit(edit => edit.insert(new vscode.Position(0, 0), "SELECT FROM;\n"))));
        editor.selection = new vscode.Selection(0, 0, 0, 12);
        await step("run the invalid SQL selection", () => execute("cohesion.runQuery"));
        const problems = () => vscode.languages.getDiagnostics(editor.document.uri).filter(d => d.source === "Cohesion");
        const failure = problems();
        assert.equal(failure.length, 1);
        assert.equal(failure[0].severity, vscode.DiagnosticSeverity.Error);
        assert.equal(editor.document.getText(failure[0].range), "FROM");
        editor.selection = new vscode.Selection(1, 0, 1, sql.length);
        await step("run the valid SQL selection", () => execute("cohesion.runQuery"));
        assert.equal(problems().length, 0);
        assert.equal(shell.views.tabs.at(-1)?.title, panel.title + " (3)");
        assert.deepEqual(shell.views.tabs.at(-1)?.views.find(view => view.kind === "table")?.rows, table.rows);
        console.log("PASS RunQuery_Selection_ShouldReplaceDiagnostics");

        await step("show the SQL editor before saving", () => vscode.window.showTextDocument(editor.document));
        const uri = await step("save the bound SQL document", () => vscode.workspace.save(editor.document.uri));
        assert.ok(uri);
        const saved = await step("show the saved SQL document", () => vscode.window.showTextDocument(uri));
        assert.ok(saved && !saved.document.isUntitled);
        saved.selection = new vscode.Selection(1, 0, 1, sql.length);
        await step("run the saved SQL selection", () => execute("cohesion.runQuery"));
        assert.equal(shell.views.tabs.length, 4);
        console.log("PASS Save_BoundQuery_ShouldKeepTarget");

        await step("verify saved document binding and duplicate suppression", async () => {
            await vscode.window.showTextDocument(saved.document);
            const text = "SELECT * FROM orders ORDER item;";
            assert.ok(await saved.edit(edit => edit.replace(new vscode.Range(
                new vscode.Position(0, 0), saved.document.positionAt(saved.document.getText().length)), text)));
            const position = new vscode.Position(0, "SELECT * FROM ".length);
            saved.selection = new vscode.Selection(position, position);
            const tables = await execute<vscode.CompletionList>("vscode.executeCompletionItemProvider", uri, position);
            assert.ok(tables.items.some(item => item.label === "orders"));
            await waitForSyntax(new vscode.Range(0, 27, 0, 31), uri);
            await execute("cohesion.runQuery");
            const problems = vscode.languages.getDiagnostics(uri).filter(item => item.source?.startsWith("Cohesion"));
            assert.equal(problems.length, 1, JSON.stringify(problems));
            assert.equal(problems[0].source, "Cohesion Language Server");
        });
        console.log("PASS RunQuery_SavedSyntaxError_ShouldAppearOnce");

        await step("upload blobs from the picker, list and tree drop", () => checkBlobUploads(shell, roots[1]));

        // Only the isolated test profile receives these settings.
        await step("update saved connection settings", () => vscode.workspace.getConfiguration("cohesion").update("toolSettings", {
            "cohesion.database": {
                connections: [{ name: "Saved", endpoint: "localhost:5740", model: "Sql", database: "sample" }]
            }
        }, vscode.ConfigurationTarget.Global));
        await step("cohesion.restart", () => execute("cohesion.restart"));
        assert.equal(shell.views.tabs.length, 0);
        const [, connections] = await step("getChildren (Database roots after restart)", () => shell.getChildren());
        const savedConnections = await step("getChildren (Connections)", () => shell.getChildren(connections));
        assert.deepEqual(savedConnections.map(node => node.label), ["Saved"]);
        const restartedLenses = await step("load CodeLens after restart", () => lenses(uri));
        assert.ok(restartedLenses.some(lens => lens.command?.command === "cohesion.tree.focus"));
        await step("complete an unbound document after host restart", async () => {
            const result = await execute<vscode.CompletionList>("vscode.executeCompletionItemProvider", uri,
                new vscode.Position(0, "SELECT * FROM ".length));
            assert.ok(result.items.some(item => item.label === "SELECT" && item.kind === vscode.CompletionItemKind.Keyword));
            assert.ok(!result.items.some(item => item.label === "orders" && item.kind === vscode.CompletionItemKind.Struct));
        });
        console.log("PASS Restart_NewSettings_ShouldReloadConnectionsAndClearBindings");
    } catch (error) {
        const diagnostics = activatedShell?.hostDiagnostics;
        console.error(`Cohesion shell state: ${diagnostics?.state ?? "unavailable"}`);
        console.error(`Cohesion host stderr (last 50 lines):\n${diagnostics?.stderr.join("\n") || "(no lines captured)"}`);
        throw error;
    }
}
