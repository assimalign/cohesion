// Mirrors tooling/Ide/Assimalign.Cohesion.Ide and its IdeJsonContext wire names.
// Node, action and panel ids are opaque. Null properties are normally omitted.
export const contractVersion = 1;

export const invalidParams = -32602;

export class RpcError extends Error {
    constructor(readonly code: number, message: string) {
        super(message);
    }
}

export interface InitializeRequest {
    contractVersion: number;
    clientName: string;
    clientVersion: string;
    settings?: Record<string, unknown>;
}

export interface InitializeResult {
    contractVersion: number;
    hostVersion: string;
    languageServer?: string;
    tools: ToolDescriptor[];
}

export interface ToolDescriptor {
    id: string;
    title: string;
    icon: string;
    languages?: QueryLanguage[];
}

export interface QueryLanguage {
    id: string;
    title: string;
    model: string;
}

export interface QueryRequest {
    language: string;
    text: string;
    targetNodeId: string;
    selectionStart?: number;
    selectionEnd?: number;
    continueOnError?: boolean;
}

export interface TreeChildren {
    toolId: string;
    parent?: string;
}

export interface TreeBranch {
    children: ToolNode[];
    parent?: ToolNode;
}

export interface TreeChanged {
    toolId: string;
    nodeId: string | null;
}

export interface ToolCommand {
    toolId: string;
    commandId: string;
    arguments: Record<string, unknown>;
    nodeId?: string;
    panelId?: string;
}

export interface ToolCommandResult {
    panel?: ToolPanel;
    message?: ToolMessage;
    changedNodes?: string[];
    openDocument?: OpenDocumentView;
}

export interface ProgressNotification {
    id: number;
    completed: number;
    total?: number;
    text?: string;
}

export interface PanelOpen {
    toolId: string;
    nodeId: string;
    actionId: string;
}

export interface PanelRows {
    panelId: string;
    tableId: string;
    offset: number;
    count: number;
}

export interface RowPage {
    nullCells?: number[];
    rows: string[][];
    totalRowCount: number;
    hasMore: boolean;
}

export interface ToolPanel {
    modelIcon?: string;
    id: string;
    title: string;
    views: ToolView[];
}

export type ToolView = ToolNode | TableView | TextView | PropertiesView | MessagesView
    | FormView | OpenDocumentView | FileTransferView | ChoiceView;

export interface ToolNode {
    kind: "node";
    id: string;
    label: string;
    icon: string;
    hasChildren: boolean;
    context: string;
    actions: ToolAction[];
    description?: string;
    properties?: ToolProperty[];
    reloadOnExpand?: boolean;
}

export interface ToolAction {
    id: string;
    title: string;
    icon: string;
    isDefault: boolean;
    invokesCommand: boolean;
    acceptsFiles?: boolean;
}

export interface TableView extends RowPage {
    kind: "table";
    id: string;
    columns: TableColumn[];
}

export type TableColumnAlignment = "left" | "center" | "right";

export interface TableColumn {
    name: string;
    typeName: string;
    alignment: TableColumnAlignment;
}

export interface TextView {
    kind: "text";
    text: string;
    language?: string;
}

export interface PropertiesView {
    kind: "properties";
    items: ToolProperty[];
}

export interface ToolProperty {
    name: string;
    value: string;
}

export interface MessagesView {
    kind: "messages";
    items: ToolMessage[];
}

export type ToolMessageSeverity = "info" | "warning" | "error";

export interface ToolMessage {
    severity: ToolMessageSeverity;
    text: string;
    elapsedMs?: number;
    affectedCount?: number;
    range?: TextRange;
}

// Half-open UTF-16 offsets in the complete submitted snapshot.
export interface TextRange {
    start: number;
    end: number;
}

export interface FormView {
    kind: "form";
    id: string;
    title: string;
    fields: FormField[];
    commandId: string;
    submitLabel: string;
}

export type FormFieldKind = "text" | "multiline" | "password" | "number" | "boolean" | "choice" | "filePath";

export interface FormField {
    id: string;
    label: string;
    kind: FormFieldKind;
    required: boolean;
    defaultValue?: string;
    choices?: string[];
    hint?: string;
}

export interface OpenDocumentView {
    kind: "openDocument";
    language: string;
    targetNodeId: string;
    initialText: string;
}

export type FileTransferDirection = "upload" | "download";

export interface FileTransferView {
    kind: "fileTransfer";
    direction: FileTransferDirection;
    suggestedFileName: string;
    commandId: string;
    multiple?: boolean;
}

export interface ChoiceView {
    kind: "choice";
    message: string;
    field: string;
    choices: ToolChoice[];
    commandId: string;
}

export interface ToolChoice {
    value: string;
    label: string;
}
