import type { FormView, TableView, ToolMessage, ToolNode, ToolView } from "../host/protocol";
import type { PageResult } from "../views/results";

// Webviews reference the current host models by index. They never choose a
// command, document, target, file path for a transfer or row request size.
export type Request =
    | { type: "ready" | "cancel" }
    | { type: "browse"; index: number }
    | { type: "submit"; values: unknown[] }
    | { type: "select" | "close"; key: number }
    | { type: "more"; key: number; index: number; offset: number }
    | { type: "navigate"; key: number; index: number; item: number }
    | { type: "form" | "node"; key: number; index: number };

export type DisplayTable = TableView & { expired: boolean };

type DisplayView = Exclude<ToolView, { kind: "messages" | "form" | "table" }>
    | DisplayTable
    | { kind: "messages"; items: (ToolMessage & { location?: string })[] }
    | { kind: "form"; title: string };

export interface ResultState {
    type: "results";
    tabs: { key: number; title: string; modelIcon?: string }[];
    selected?: number;
    views: DisplayView[];
}

export type Update = ResultState
    | ({ type: "page"; key: number; index: number; offset: number } & PageResult)
    | { type: "details"; node?: ToolNode; modelIcon?: string }
    | { type: "form"; form: FormView }
    | { type: "validation"; index?: number; error: string }
    | { type: "path"; index: number; path: string };
