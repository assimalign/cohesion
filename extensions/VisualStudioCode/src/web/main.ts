import type { ToolNode, ToolProperty } from "../host/protocol";
import { detailRows } from "./details";
import { button, element, vscode } from "./dom";
import { renderForm } from "./form";
import type { ResultState, Update } from "./messages";
import { resultTable } from "./table";

const root = document.querySelector("main")!;
const tables = new Map<number, ReturnType<typeof resultTable>>();
let form: ReturnType<typeof renderForm> | undefined;

function properties(items: ToolProperty[]) {
    const list = element("dl");
    for (const { name, value } of items) {
        list.append(element("dt", "", name), element("dd", "", value));
    }
    return list;
}

const models = new Map([
    ["model.sql", "SQL"], ["model.documents", "Documents"], ["model.graph", "Graph"],
    ["model.keyvalue", "Key-Value"], ["model.blob", "Blob"]
]);

function heading(title: string, icon?: string) {
    const header = element("h2", "heading");
    const model = icon && models.get(icon);
    if (model) {
        header.dataset.model = icon;
        header.append(element("span", "model", model));
    }
    header.append(element("span", "", title));
    return header;
}

function details(node?: ToolNode, modelIcon?: string) {
    if (!node) {
        root.replaceChildren(element("p", "muted", "Select a node to see its properties."));
        return;
    }
    root.replaceChildren(heading("Properties", modelIcon), properties(detailRows(node)));
    if (node.description) {
        root.append(element("p", "detail-description", node.description));
    }
}

function tabBar(state: ResultState) {
    const bar = element("div", "tabs");
    bar.role = "tablist";
    bar.ariaLabel = "Results";
    state.tabs.forEach(({ key, title, modelIcon }, index) => {
        const active = key === state.selected;
        const entry = element("div", "entry");
        entry.dataset.model = modelIcon ?? "";
        const tab = button(title, () => vscode.postMessage({ type: "select", key }));
        tab.role = "tab";
        tab.id = "tab-" + key;
        tab.ariaSelected = String(active);
        tab.setAttribute("aria-controls", "panel");
        tab.ariaKeyShortcuts = "Delete";
        tab.tabIndex = active ? 0 : -1;
        const close = button("×", () => vscode.postMessage({ type: "close", key }), "close");
        close.ariaLabel = "Close " + title;
        close.tabIndex = -1;
        tab.onkeydown = event => {
            const count = state.tabs.length;
            let next: number;
            switch (event.key) {
                case "ArrowLeft": next = (index + count - 1) % count; break;
                case "ArrowRight": next = (index + 1) % count; break;
                case "Home": next = 0; break;
                case "End": next = count - 1; break;
                case "Delete": close.click(); return;
                default: return;
            }
            event.preventDefault();
            vscode.postMessage({ type: "select", key: state.tabs[next].key });
        };
        entry.append(tab, close);
        bar.append(entry);
    });
    return bar;
}

function results(state: ResultState) {
    tables.clear();
    const key = state.selected;
    if (key === undefined) {
        root.replaceChildren(element("p", "muted", "Run a query or open a tool action to see results."));
        return;
    }

    const focus = document.activeElement?.closest(".tabs");
    const bar = tabBar(state);
    const panel = element("section");
    panel.role = "tabpanel";
    panel.id = "panel";
    panel.tabIndex = 0;
    panel.setAttribute("aria-labelledby", "tab-" + key);

    const current = state.tabs.find(tab => tab.key === key);
    if (current) {
        panel.append(heading(current.title, current.modelIcon));
    }

    state.views.forEach((view, index) => {
        switch (view.kind) {
            case "table":
                tables.set(index, resultTable(panel, view, key, index));
                break;
            case "text": {
                const content = element("pre", "result-text", view.text);
                content.tabIndex = 0;
                panel.append(content);
                break;
            }
            case "properties":
                panel.append(properties(view.items));
                break;
            case "form":
                panel.append(button(view.title, () => vscode.postMessage({ type: "form", key, index }), "secondary action"));
                break;
            case "node": {
                const label = view.actions.length
                    ? button(view.label, () => vscode.postMessage({ type: "node", key, index }), "link")
                    : element("span", "", view.label);
                const line = element("div", "line");
                line.append(label, view.description ?? "");
                panel.append(line);
                break;
            }
            case "messages":
                view.items.forEach((message, item) => {
                    const line = element("div", "line");
                    line.append(element("span", message.severity, message.severity), element("span", "", message.text));
                    if (message.location) {
                        line.append(button(message.location, () =>
                            vscode.postMessage({ type: "navigate", key, index, item }), "link"));
                    }
                    if (message.elapsedMs !== undefined) {
                        line.append(element("span", "muted", `${message.elapsedMs.toLocaleString()} ms`));
                    }
                    if (message.affectedCount !== undefined) {
                        line.append(element("span", "muted", `${message.affectedCount.toLocaleString()} affected`));
                    }
                    panel.append(line);
                });
                break;
        }
    });

    root.replaceChildren(bar, panel);
    const selected = document.getElementById("tab-" + key);
    selected?.parentElement?.scrollIntoView({ inline: "nearest" });
    if (focus) {
        selected?.focus();
    }
}

window.addEventListener("message", ({ data }: MessageEvent<Update>) => {
    switch (data.type) {
        case "details": details(data.node, data.modelIcon); break;
        case "results": results(data); break;
        case "page": tables.get(data.index)?.(data); break;
        case "form": form = renderForm(root, data.form); break;
        case "path":
        case "validation":
            form?.(data);
            break;
    }
});
vscode.postMessage({ type: "ready" });
