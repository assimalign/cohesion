import { once } from "node:events";
import { connect } from "node:net";
import type { LogOutputChannel } from "vscode";
import { LanguageClient, type StreamInfo } from "vscode-languageclient/node";
import { languages } from "../query/query";

export const documentSelector = languages.flatMap(language =>
    ["file", "untitled"].map(scheme => ({ language, scheme })));

export function languageClient(endpoint: string, outputChannel: LogOutputChannel): LanguageClient {
    async function open(): Promise<StreamInfo> {
        const socket = connect(endpoint);
        await once(socket, "connect");
        return { reader: socket, writer: socket };
    }
    return new LanguageClient("cohesion", "Cohesion Language Server", open, {
        documentSelector, outputChannel
    });
}
