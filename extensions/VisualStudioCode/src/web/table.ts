import type { RowPage, TableView } from "../host/protocol";
import { appendPage, expiredResultMessage, tableJson } from "../views/results";
import { button, element, vscode } from "./dom";
import type { DisplayTable, Update } from "./messages";

function grid(table: TableView): HTMLTableElement {
    const root = element("table");
    root.role = "grid";
    root.ariaLabel = "Result rows";
    const header = root.createTHead().insertRow();
    table.columns.forEach(column => {
        const cell = element("th", column.alignment, column.name);
        cell.role = "columnheader";
        cell.tabIndex = -1;
        cell.append(element("span", "type", column.typeName));
        header.append(cell);
    });
    root.createTBody();

    // One tab stop per grid. Arrow keys also work on the header of an empty result.
    let active = header.cells[0];
    if (active) {
        active.tabIndex = 0;
    }
    root.addEventListener("focusin", event => {
        const cell = event.target;
        if (cell instanceof HTMLTableCellElement) {
            active.tabIndex = -1;
            active = cell;
            active.tabIndex = 0;
        }
    });
    root.onkeydown = event => {
        let row = (active.parentElement as HTMLTableRowElement).rowIndex;
        let column = active.cellIndex;
        switch (event.key) {
            case "ArrowLeft": column--; break;
            case "ArrowRight": column++; break;
            case "ArrowUp": row--; break;
            case "ArrowDown": row++; break;
            case "Home":
                column = 0;
                if (event.ctrlKey) row = 0;
                break;
            case "End":
                column = header.cells.length - 1;
                if (event.ctrlKey) row = root.rows.length - 1;
                break;
            default: return;
        }
        event.preventDefault();
        root.rows[row]?.cells[column]?.focus();
    };
    return root;
}

type PageUpdate = Extract<Update, { type: "page" }>;

export function resultTable(parent: HTMLElement, table: DisplayTable, key: number, index: number) {
    const toolbar = element("div", "toolbar");
    const count = element("span", "muted");
    count.role = "status";
    const frame = element("div", "grid-frame");
    const data = grid(table);
    const json = element("pre");
    json.tabIndex = 0;
    frame.append(data, json);

    const showTable = button("Table", () => toggle(false));
    const showJson = button("JSON", () => toggle(true));
    const toggleGroup = element("div", "toggle");
    toggleGroup.role = "group";
    toggleGroup.ariaLabel = "Result format";
    toggleGroup.append(showTable, showJson);
    const more = button("Load more", () => {
        error.textContent = "";
        more.disabled = true;
        vscode.postMessage({ type: "more", key, index, offset: table.rows.length });
    }, "secondary");
    const error = element("span", "error");
    error.role = "alert";
    toolbar.append(toggleGroup, count, more, error);

    function toggle(asJson: boolean) {
        showTable.ariaPressed = String(!asJson);
        showJson.ariaPressed = String(asJson);
        data.hidden = asJson;
        json.hidden = !asJson;
        json.textContent = asJson ? tableJson(table) : "";
        frame.scrollTo(0, 0);
    }

    function append(page: RowPage) {
        const nulls = new Set(page.nullCells);
        for (const [index, values] of page.rows.entries()) {
            const row = data.tBodies[0].insertRow();
            table.columns.forEach(({ alignment }, i) => {
                const cell = row.insertCell();
                cell.role = "gridcell";
                cell.className = alignment;
                if (nulls.has(index * table.columns.length + i)) {
                    cell.classList.add("null");
                }
                cell.title = cell.textContent = values[i] ?? "";
                cell.tabIndex = -1;
            });
        }
        const loaded = table.rows.length;
        const total = page.totalRowCount;
        const prefix = loaded === total ? "" : `${loaded.toLocaleString()} of `;
        count.textContent = `${prefix}${total.toLocaleString()} ${total === 1 ? "row" : "rows"}`;
        more.hidden = !page.hasMore;
        more.disabled = false;
        if (!json.hidden) {
            json.textContent = tableJson(table);
        }
    }

    function expire() {
        more.hidden = true;
        error.textContent = expiredResultMessage;
    }

    toggle(false);
    append(table);
    if (table.expired) {
        expire();
    }
    parent.append(toolbar, frame);
    return (message: PageUpdate) => {
        if (message.key !== key || message.offset !== table.rows.length) {
            return;
        }
        if ("page" in message) {
            appendPage(table, message.page);
            append(message.page);
        } else if ("expired" in message) {
            expire();
        } else {
            more.disabled = false;
            error.textContent = message.error;
        }
    };
}
