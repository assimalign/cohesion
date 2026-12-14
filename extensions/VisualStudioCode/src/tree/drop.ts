import * as vscode from "vscode";

export async function droppedFilePaths(data: vscode.DataTransfer): Promise<string[]> {
    const list = await data.get("text/uri-list")?.asString();
    const entries = list?.split(/\r?\n/).map(line => line.trim())
        .filter(line => line && !line.startsWith("#")) ?? [];
    const uris: (vscode.Uri | undefined)[] = entries.map(entry => vscode.Uri.parse(entry, true));
    if (!uris.length) {
        for (const [, item] of data) {
            const file = item.asFile();
            if (file) {
                uris.push(file.uri);
            }
        }
    }

    const paths: string[] = [];
    for (const uri of uris) {
        // OS drops come from the desktop running the UI, which may be on a different machine.
        if (!uri || uri.scheme !== "file" || vscode.env.remoteName !== undefined) {
            throw new Error("Drop files from this machine in a local VS Code window.");
        }
        paths.push(uri.fsPath);
    }
    return paths;
}
