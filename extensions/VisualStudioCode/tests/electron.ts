import * as assert from "node:assert/strict";
import * as vscode from "vscode";
import type { activate } from "../src/extension";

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
        console.log("PASS Restart_NewSettings_ShouldReloadConnectionsAndClearBindings");
    } catch (error) {
        const diagnostics = activatedShell?.hostDiagnostics;
        console.error(`Cohesion shell state: ${diagnostics?.state ?? "unavailable"}`);
        console.error(`Cohesion host stderr (last 50 lines):\n${diagnostics?.stderr.join("\n") || "(no lines captured)"}`);
        throw error;
    }
}
