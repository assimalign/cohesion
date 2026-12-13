import * as assert from "node:assert/strict";
import * as vscode from "vscode";
import type { activate } from "../src/extension";

const execute = vscode.commands.executeCommand;

export async function run(): Promise<void> {
    const extension = vscode.extensions.getExtension<ReturnType<typeof activate>>("assimalign.cohesion-vscode");
    assert.ok(extension);
    const shell = await extension.activate();
    assert.ok(extension.isActive && shell);
    await execute("cohesion.tree.focus");
    const roots = await shell.getChildren();
    assert.equal(shell.tree.title, "Database");
    assert.deepEqual(roots.map(node => node.label), ["Running locally", "Connections"]);
    const programs = await shell.getChildren(roots[0]);
    const sample = programs.find(node => node.description === "PID " + process.env.SAMPLE_PID);
    assert.ok(sample);
    const [engine] = await shell.getChildren(sample);
    assert.equal(engine.label, "sample-sql");
    const [database] = await shell.getChildren(engine);
    assert.equal(database.label, "sample");
    const before = vscode.window.activeTextEditor;
    await shell.tree.reveal(database, { select: true, expand: true });
    assert.equal(vscode.window.activeTextEditor, before);
    console.log("PASS Activate_WithSampleHost_ShouldDiscoverDatabase");

    await execute("cohesion.defaultAction", database);
    const editor = vscode.window.activeTextEditor;
    assert.ok(editor);
    assert.ok(editor.document.isUntitled);
    assert.ok(editor.document.fileName.endsWith("sample 1.csql"));
    assert.equal(editor.document.languageId, "cohesion-sql");
    const lenses = (uri: vscode.Uri) => execute<vscode.CodeLens[]>("vscode.executeCodeLensProvider", uri);
    const bound = await lenses(editor.document.uri);
    assert.ok(bound.some(lens => lens.range.start.line === 0 && lens.command?.command === "cohesion.runQuery"));
    assert.ok(bound.some(lens => lens.command?.title === database.label));
    const sql = "SELECT 42 AS answer, 'x' AS label";
    assert.ok(await editor.edit(edit => edit.insert(new vscode.Position(0, 0), sql)));
    await execute("cohesion.runQuery");
    const [panel] = shell.views.tabs;
    const table = panel.views.find(view => view.kind === "table");
    assert.ok(table);
    assert.deepEqual(table.columns.map(column => column.name), ["answer", "label"]);
    assert.deepEqual(table.rows, [["42", "x"]]);
    console.log("PASS RunQuery_BoundDocument_ShouldReturnTable");

    await vscode.window.showTextDocument(editor.document);
    assert.ok(await editor.edit(edit => edit.insert(new vscode.Position(0, 0), "SELECT FROM;\n")));
    editor.selection = new vscode.Selection(0, 0, 0, 12);
    await execute("cohesion.runQuery");
    const problems = () => vscode.languages.getDiagnostics(editor.document.uri).filter(d => d.source === "Cohesion");
    const failure = problems();
    assert.equal(failure.length, 1);
    assert.equal(failure[0].severity, vscode.DiagnosticSeverity.Error);
    assert.equal(editor.document.getText(failure[0].range), "FROM");
    editor.selection = new vscode.Selection(1, 0, 1, sql.length);
    await execute("cohesion.runQuery");
    assert.equal(problems().length, 0);
    assert.equal(shell.views.tabs.at(-1)?.title, panel.title + " (3)");
    assert.deepEqual(shell.views.tabs.at(-1)?.views.find(view => view.kind === "table")?.rows, table.rows);
    console.log("PASS RunQuery_Selection_ShouldReplaceDiagnostics");

    await vscode.window.showTextDocument(editor.document);
    const uri = await vscode.workspace.save(editor.document.uri);
    assert.ok(uri);
    const saved = await vscode.window.showTextDocument(uri);
    assert.ok(saved && !saved.document.isUntitled);
    saved.selection = new vscode.Selection(1, 0, 1, sql.length);
    await execute("cohesion.runQuery");
    assert.equal(shell.views.tabs.length, 4);
    console.log("PASS Save_BoundQuery_ShouldKeepTarget");

    // Only the isolated test profile receives these settings.
    await vscode.workspace.getConfiguration("cohesion").update("toolSettings", {
        "cohesion.database": {
            connections: [{ name: "Saved", endpoint: "localhost:5740", model: "Sql", database: "sample" }]
        }
    }, vscode.ConfigurationTarget.Global);
    await execute("cohesion.restart");
    assert.equal(shell.views.tabs.length, 0);
    const [, connections] = await shell.getChildren();
    assert.deepEqual((await shell.getChildren(connections)).map(node => node.label), ["Saved"]);
    assert.ok((await lenses(uri)).some(lens => lens.command?.command === "cohesion.tree.focus"));
    console.log("PASS Restart_NewSettings_ShouldReloadConnectionsAndClearBindings");
}
