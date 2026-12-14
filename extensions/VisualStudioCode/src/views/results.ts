import { invalidParams, RpcError } from "../host/protocol";
import type { FormView, PanelRows, RowPage, TableView, TextRange, ToolNode, ToolPanel } from "../host/protocol";

export interface PanelActions {
    form(view: FormView): void | Promise<void>;
    node?(node: ToolNode): void;
    location?(range: TextRange): string | undefined;
    navigate?(range: TextRange): void;
}

interface ResultTab {
    key: number;
    title: string;
    panel: ToolPanel;
    actions: PanelActions;
}

export type PageResult = { page: RowPage } | { expired: true } | { error: string };

export const expiredResultMessage = "This result is no longer available. Run the query again.";

// Pages use local cell indices. Keep the retained model valid across tab switches and JSON toggles.
export function appendPage(table: TableView, page: RowPage) {
    const first = table.rows.length * table.columns.length;
    if (page.nullCells?.length) {
        const indices = table.nullCells ??= [];
        for (const index of page.nullCells) {
            indices.push(first + index);
        }
    }
    table.rows.push(...page.rows);
}

export class Results {
    readonly tabs: ResultTab[] = [];
    selected?: ResultTab;
    private readonly runs = new Map<string, number>();
    private readonly loading = new WeakSet<TableView>();
    private readonly expired = new WeakSet<TableView>();
    private nextKey = 0;

    show(panel: ToolPanel, actions: PanelActions): void {
        const index = this.tabs.findIndex(tab => tab.panel.id === panel.id);
        const previous = this.tabs[index];
        const title = previous?.panel.title === panel.title ? previous.title : this.nextTitle(panel.title);
        // Even an in-place replacement gets a new key. Old webview events cannot act on it.
        const tab = { key: ++this.nextKey, title, panel, actions };
        if (index < 0) {
            this.tabs.push(tab);
        } else {
            this.tabs[index] = tab;
        }
        this.selected = tab;
    }

    private nextTitle(base: string): string {
        let count = this.runs.get(base) ?? 0;
        let title: string;
        do {
            title = ++count === 1 ? base : `${base} (${count})`;
        } while (this.tabs.some(tab => tab.title === title));
        this.runs.set(base, count);
        return title;
    }

    close(tab: ResultTab): void {
        const index = this.tabs.indexOf(tab);
        if (index < 0) {
            return;
        }
        this.tabs.splice(index, 1);
        if (tab === this.selected) {
            this.selected = this.tabs[index] ?? this.tabs[index - 1];
        }
    }

    clear(): void {
        this.tabs.length = 0;
        this.selected = undefined;
        this.runs.clear();
    }

    isExpired(table: TableView): boolean {
        return this.expired.has(table);
    }

    async more(tab: ResultTab, table: TableView, offset: number,
        fetch: (request: PanelRows) => Promise<RowPage>): Promise<PageResult | undefined> {
        const count = Math.min(200, 10_000 - offset);
        if (!table.hasMore || count <= 0 || offset !== table.rows.length || this.loading.has(table)) {
            return;
        }
        this.loading.add(table);
        try {
            const page = await fetch({ panelId: tab.panel.id, tableId: table.id, offset, count });
            if (!this.tabs.includes(tab)) {
                return;
            }
            const rows = page.rows.slice(0, count);
            appendPage(table, { ...page, rows });
            table.totalRowCount = page.totalRowCount;
            table.hasMore = page.hasMore && rows.length > 0 && table.rows.length < 10_000;
            return { page: { ...page, rows, hasMore: table.hasMore } };
        } catch (error) {
            if (!this.tabs.includes(tab)) {
                return;
            }
            // The host uses InvalidParams for an unknown table. The offset and count are valid here.
            if (error instanceof RpcError && error.code === invalidParams) {
                this.expired.add(table);
                table.hasMore = false;
                return { expired: true };
            }
            return { error: error instanceof Error ? error.message : String(error) };
        } finally {
            this.loading.delete(table);
        }
    }
}

const numericTypes = new Set(["Int8", "Int16", "Int32", "Int64", "Float32", "Float64", "Decimal"]);
const jsonNumber = /^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?$/;

function cellJson(typeName: string, text: string): string {
    if (text === "NULL" && typeName !== "String" && typeName !== "Character") {
        return "null";
    }
    if (numericTypes.has(typeName) && jsonNumber.test(text)) {
        return text;
    }
    if (typeName === "Boolean" && (text === "true" || text === "false")) {
        return text;
    }
    if (typeName === "Json" || typeName === "JsonBinary") {
        const value = text.trim();
        if (value.startsWith("{") || value.startsWith("[")) {
            try {
                JSON.parse(text);
                // Keep the original tokens so numbers inside documents retain their precision too.
                return value.replace(/\r\n?|\n/g, "\n    ");
            } catch {
                // A malformed document is still useful as a display string.
            }
        }
    }
    return JSON.stringify(text);
}

export function tableJson(table: TableView): string {
    const keys = new Set<string>();
    const columns = table.columns.map(({ name, typeName }) => {
        let key = name;
        for (let i = 2; keys.has(key); i++) {
            key = `${name} (${i})`;
        }
        keys.add(key);
        return { key: JSON.stringify(key), typeName };
    });
    if (!table.rows.length) {
        return "[]";
    }
    const nulls = new Set(table.nullCells);
    const rows = table.rows.map((row, index) => {
        const fields = columns.flatMap(({ key, typeName }, i) =>
            row[i] === undefined ? [] : [`    ${key}: ${nulls.has(index * columns.length + i) ? "null" : cellJson(typeName, row[i])}`]);
        return fields.length ? `  {\n${fields.join(",\n")}\n  }` : "  {}";
    });
    return `[\n${rows.join(",\n")}\n]`;
}
