import * as assert from "node:assert/strict";
import { test } from "node:test";
import { pickHostFile, pickHostFiles, type FileDialogs } from "../src/files";

function uri(scheme: string, fsPath: string, authority = "") {
    return { scheme, authority, fsPath };
}

type TestUri = ReturnType<typeof uri>;

function picker(selection?: TestUri, workspaceFolder?: TestUri, remoteName?: string) {
    const errors: string[] = [];
    const defaults: (TestUri | undefined)[] = [];
    const dialogs: FileDialogs<TestUri> = {
        remoteName,
        workspaceFolder,
        homeFolder: () => uri("file", "/home/user"),
        joinPath: (folder, name) => ({ ...folder, fsPath: folder.fsPath + "/" + name }),
        open: async () => selection,
        save: async defaultUri => {
            defaults.push(defaultUri);
            return selection;
        },
        showError: message => errors.push(message)
    };
    return { dialogs, defaults, errors };
}

test("PickHostFile_LocalWindow_ShouldAcceptFileOnly", async () => {
    const selected = picker(uri("file", "/tmp/data"));
    const remote = picker(uri("vscode-remote", "/tmp/data", "ssh-remote+host"));

    assert.equal(await pickHostFile(selected.dialogs), "/tmp/data");
    assert.equal(await pickHostFile(remote.dialogs), undefined);
    assert.deepEqual(remote.errors, ["Choose a file on this machine."]);
});

test("PickHostFiles_MixedLocations_ShouldRefuseTheEntireSelection", async () => {
    const selected = picker();
    const first = uri("file", "/tmp/one.txt");
    const second = uri("file", "/tmp/two.txt");

    assert.deepEqual(await pickHostFiles(async () => [first, second], selected.dialogs), [first.fsPath, second.fsPath]);
    assert.equal(await pickHostFiles(async () => [first, uri("vscode-remote", "/tmp/data")], selected.dialogs), undefined);
    assert.equal(await pickHostFiles(async () => [], selected.dialogs), undefined);
    assert.deepEqual(selected.errors, ["Choose a file on this machine."]);
});

test("PickHostFile_LocalSave_ShouldDefaultToWorkspaceOrHome", async () => {
    const workspace = picker(undefined, uri("file", "/projects/demo"));
    const empty = picker();

    await pickHostFile(workspace.dialogs, "folder/blob.bin");
    await pickHostFile(empty.dialogs, "blob.bin");

    assert.deepEqual(workspace.defaults, [uri("file", "/projects/demo/blob.bin")]);
    assert.deepEqual(empty.defaults, [uri("file", "/home/user/blob.bin")]);
    assert.deepEqual(empty.errors, []);
});

test("PickHostFile_RemoteWorkspaceUri_ShouldPreserveAuthorityAndRejectOtherHosts", async () => {
    const workspace = uri("vscode-remote", "/projects/demo", "ssh-remote+host");
    const chosen = picker(uri("vscode-remote", "/tmp/chosen.bin", workspace.authority), workspace, "ssh-remote");
    const otherHost = picker(uri("vscode-remote", "/tmp/chosen.bin", "ssh-remote+other"), workspace, "ssh-remote");
    const local = picker(uri("file", "/tmp/chosen.bin"), workspace, "ssh-remote");

    assert.equal(await pickHostFile(chosen.dialogs, "blob.bin"), "/tmp/chosen.bin");
    assert.deepEqual(chosen.defaults, [uri("vscode-remote", "/projects/demo/blob.bin", workspace.authority)]);
    assert.equal(await pickHostFile(otherHost.dialogs), undefined);
    assert.equal(await pickHostFile(local.dialogs, "blob.bin"), undefined);
    assert.deepEqual(otherHost.errors, ["Choose a file on the remote machine."]);
    assert.deepEqual(local.errors, otherHost.errors);
});

test("PickHostFile_RemoteExtensionHost_ShouldRejectLocalPickerUris", async () => {
    const workspace = uri("file", "/projects/demo");
    const remote = picker(uri("file", "/projects/demo/blob.bin"), workspace, "wsl");
    const local = picker(uri("vscode-local", "/tmp/blob.bin"), workspace, "wsl");

    assert.equal(await pickHostFile(remote.dialogs), "/projects/demo/blob.bin");
    assert.equal(await pickHostFile(local.dialogs), undefined);
    assert.deepEqual(local.errors, ["Choose a file on the remote machine."]);
});

test("PickHostFile_RemoteWindowWithoutFolder_ShouldLeaveSaveDefaultToVSCode", async () => {
    const remote = picker(uri("file", "/tmp/blob.bin"), undefined, "dev-container");
    const cancelled = picker(undefined, undefined, "dev-container");

    assert.equal(await pickHostFile(remote.dialogs, "blob.bin"), "/tmp/blob.bin");
    assert.deepEqual(remote.defaults, [undefined]);
    assert.equal(await pickHostFile(cancelled.dialogs), undefined);
    assert.deepEqual(cancelled.errors, []);
});
