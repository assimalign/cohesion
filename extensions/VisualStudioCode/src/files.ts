import { basename } from "node:path";
import type { Uri } from "vscode";

type FileUri = Pick<Uri, "scheme" | "authority" | "fsPath">;

interface FileLocation<T extends FileUri> {
    remoteName: string | undefined;
    workspaceFolder?: T;
    showError(message: string): void;
}

export interface FileDialogs<T extends FileUri> extends FileLocation<T> {
    homeFolder(): T;
    joinPath(folder: T, name: string): T;
    open(): Thenable<T | undefined>;
    save(defaultUri?: T): Thenable<T | undefined>;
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

    return file && hostPath(file, dialogs);
}

export async function pickHostFiles<T extends FileUri>(open: () => Thenable<readonly T[] | undefined>,
    location: FileLocation<T>): Promise<string[] | undefined> {
    const files = await open();
    if (files?.length) {
        const paths: string[] = [];
        for (const file of files) {
            const path = hostPath(file, location);
            if (path === undefined) {
                return;
            }
            paths.push(path);
        }
        return paths;
    }
}

function hostPath<T extends FileUri>(file: T, { remoteName, workspaceFolder, showError }: FileLocation<T>) {
    const remote = remoteName !== undefined;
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
    showError(remote ? "Choose a file on the remote machine." : "Choose a file on this machine.");
}
