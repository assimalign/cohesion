import * as assert from "node:assert/strict";
import { mock } from "node:test";
import * as vscode from "vscode";
import type { activate } from "../src/extension";
import type { FormView, ToolNode, ToolPanel } from "../src/host/protocol";
import type { PanelActions } from "../src/views/results";

const execute = vscode.commands.executeCommand;

function listing(panel: ToolPanel) {
    const table = panel.views.find(view => view.kind === "table");
    assert.ok(table);
    return table.rows;
}

export async function checkBlobUploads(shell: NonNullable<ReturnType<typeof activate>>, connections: ToolNode): Promise<void> {
    const [connection] = await shell.getChildren(connections);
    assert.equal(connection.label, "Blob fixture");
    const [database] = await shell.getChildren(connection);
    assert.equal(database.label, "uploads");
    await shell.tree.reveal(database, { expand: true });
    const containers = await shell.getChildren(database);
    assert.deepEqual(containers.map(node => node.label), ["archive", "files", "System"]);
    const archive = containers.find(node => node.label === "archive");
    const container = containers.find(node => node.label === "files");
    assert.ok(archive && container);
    assert.deepEqual(archive.properties, [{ name: "Owner", value: "Schema" }, { name: "Owning schema", value: "uploads" }]);
    assert.deepEqual(container.properties, [{ name: "Owner", value: "Adhoc" }, { name: "Owning schema", value: "None" }]);
    assert.ok(container.actions.some(action => action.title === "Upload files..." && action.acceptsFiles));
    console.log("PASS BlobUpload_ExpandDatabase_ShouldListBothContainerOwners");

    const workspace = vscode.workspace.workspaceFolders?.[0]?.uri;
    assert.ok(workspace);
    const write = async (name: string, content: string) => {
        const uri = vscode.Uri.joinPath(workspace, name);
        await vscode.workspace.fs.writeFile(uri, Buffer.from(content));
        return uri;
    };
    const first = await write("a.txt", "first");
    const second = await write("b.json", "{}");
    const third = await write("c.md", "# Third");
    const messages: string[] = [];
    const errors: string[] = [];
    let selectedFiles: vscode.Uri[] | undefined = [first, second];
    let listActions: PanelActions | undefined;
    const show = shell.views.show.bind(shell.views);
    mock.method(shell.views, "show", async (panel: ToolPanel, actions: PanelActions) => {
        if (panel.title === "files blobs") {
            listActions = actions;
        }
        await show(panel, actions);
    });
    mock.method(shell.views, "form", async (form: FormView, submit: (args: Record<string, string>, signal: AbortSignal) => Promise<void>) => {
        assert.equal(form.title, "Upload files");
        await submit({ prefix: "images" }, new AbortController().signal);
    });
    mock.method(vscode.window, "showQuickPick", async (items: vscode.QuickPickItem[]) =>
        items.find(item => item.label === "Upload files..."));
    const picker = mock.method(vscode.window, "showOpenDialog", async (options: vscode.OpenDialogOptions) => {
        assert.equal(options.canSelectMany, true);
        return selectedFiles;
    });
    const progress = mock.method(vscode.window, "withProgress");
    const choice = mock.method(vscode.window, "showWarningMessage", async (message: string, options: vscode.MessageOptions, ...labels: string[]) => {
        assert.equal(message, "1 of 2 blobs already exist in files: a.txt");
        assert.equal(options.modal, true);
        assert.deepEqual(labels, ["Skip existing", "Replace all"]);
        return labels[0];
    });
    mock.method(vscode.window, "showInformationMessage", async (message: string) => { messages.push(message); });
    mock.method(vscode.window, "showErrorMessage", async (message: string) => { errors.push(message); });

    try {
        await shell.tree.reveal(container, { select: true });
        const initialTabs = shell.views.tabs.length;
        const initialProgress = progress.mock.callCount();
        await execute("cohesion.runAction", container);
        assert.equal(messages.at(-1), "Uploaded 2 blobs (7 B).", errors.join("\n"));
        assert.equal(shell.views.tabs.length, initialTabs);
        assert.equal(picker.mock.callCount(), 1);
        assert.equal(progress.mock.callCount(), initialProgress + 1);
        console.log("PASS BlobUpload_TreeAction_ShouldPickTwoFiles");

        await write("a.txt", "replacement");
        selectedFiles = [first, third];
        await execute("cohesion.runAction", container);
        assert.equal(choice.mock.callCount(), 1);
        assert.equal(progress.mock.callCount(), initialProgress + 2);
        assert.equal(messages.at(-1), "Uploaded 1 blob (7 B). Skipped 1 that already exist.", errors.join("\n"));
        await execute("cohesion.defaultAction", container);
        const list = shell.views.tabs.at(-1);
        assert.ok(list && listActions);
        assert.deepEqual(listing(list).map(row => row.slice(0, 3)), [
            ["a.txt", "5", "text/plain"], ["b.json", "2", "application/json"], ["c.md", "7", "text/markdown"]
        ]);
        console.log("PASS BlobUpload_Conflict_ShouldSkipExistingAfterOneModal");

        const upload = list.views.find(view => view.kind === "form" && view.title === "Upload files");
        assert.ok(upload?.kind === "form");
        assert.equal(upload.fields[0].hint, "images/");
        selectedFiles = [first, second];
        await listActions.form(upload);
        const refreshed = shell.views.tabs.at(-1);
        assert.ok(refreshed);
        assert.equal(refreshed.id, list.id);
        assert.equal(shell.views.tabs.length, initialTabs + 1);
        assert.deepEqual(listing(refreshed).map(row => row[0]), ["a.txt", "b.json", "c.md", "images/a.txt", "images/b.json"]);
        assert.equal(picker.mock.callCount(), 3);
        assert.equal(choice.mock.callCount(), 1);
        console.log("PASS BlobUpload_ListForm_ShouldAddPrefixAndKeepPanel");

        const dropOne = await write("drop one.png", "png");
        const dropTwo = await write("drop two.svg", "<svg/>");
        const data = new vscode.DataTransfer();
        data.set("text/uri-list", new vscode.DataTransferItem(`# Files from Explorer\r\n${dropOne}\r\n${dropTwo}\r\n`));
        const drag = new vscode.CancellationTokenSource();
        try {
            await shell.dropController.handleDrop?.(container, data, drag.token);
        } finally {
            drag.dispose();
        }
        assert.equal(messages.at(-1), "Uploaded 2 blobs (9 B).", errors.join("\n"));
        assert.equal(shell.views.tabs.length, initialTabs + 1);
        assert.equal(picker.mock.callCount(), 3);
        await execute("cohesion.defaultAction", container);
        const afterDrop = shell.views.tabs.at(-1);
        assert.ok(afterDrop);
        assert.deepEqual(listing(afterDrop).filter(row => row[0].startsWith("drop")).map(row => row.slice(0, 3)), [
            ["drop one.png", "3", "image/png"], ["drop two.svg", "6", "image/svg+xml"]
        ]);
        assert.deepEqual(errors, []);
        console.log("PASS BlobUpload_TreeDrop_ShouldUploadTwoFiles");

        const [statistics] = await shell.getChildren(containers[2]);
        assert.equal(statistics.label, "Container statistics");
        await execute("cohesion.defaultAction", statistics);
        const preview = shell.views.tabs.at(-1);
        assert.ok(preview);
        assert.deepEqual(listing(preview).map(row => row.slice(0, 3)), [["archive", "0", "0"], ["files", "7", "36"]]);
        console.log("PASS BlobStatistics_ShowStatistics_ShouldIncludeUploadedFiles");
    } finally {
        mock.restoreAll();
    }
}
