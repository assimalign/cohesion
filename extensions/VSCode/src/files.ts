import { basename } from "node:path";
import type { Uri } from "vscode";

type FileUri = Pick<Uri, "scheme" | "authority" | "fsPath">;

export interface FileDialogs<T extends FileUri> {
    remoteName: string | undefined;
    workspaceFolder?: T;
    homeFolder(): T;
    joinPath(folder: T, name: string): T;
    open(): Thenable<T | undefined>;
    save(defaultUri?: T): Thenable<T | undefined>;
    showError(message: string): void;
}

export async function pickHostFile<T extends FileUri>(dialogs: FileDialogs<T>, suggestedName?: string): Promise<string | undefined> {
    const { remoteName, workspaceFolder } = dialogs;
    const remote = remoteName !== undefined;
    let file: T | undefined;
    if (suggestedName === undefined) {
        file = await dialogs.open();
    } else {
        const folder = workspaceFolder ?? (remote ? undefined : dialogs.homeFolder());
        file = await dialogs.save(folder && dialogs.joinPath(folder, basename(suggestedName)));
    }

    if (!file) {
        return;
    }
    if (!remote && file.scheme === "file") {
        return file.fsPath;
    }
    if (remote) {
        // The remote extension host receives its own files as file: and local
        // picker selections as vscode-local:. An explicit remote workspace URI
        // carries its authority. The stable API exposes remoteName only.
        const { scheme, authority } = workspaceFolder ?? { scheme: "file", authority: "" };
        if ((scheme === "file" || (scheme === "vscode-remote" && authority)) &&
            file.scheme === scheme && file.authority === authority) {
            return file.fsPath;
        }
    }
    dialogs.showError(remote ? "Choose a file on the remote machine." : "Choose a file on this machine.");
}
