import type { Request } from "./messages";

declare function acquireVsCodeApi(): { postMessage(message: Request): void };
export const vscode = acquireVsCodeApi();

// Host and database strings only ever supply text, never markup.
export function element<K extends keyof HTMLElementTagNameMap>(tag: K, className = "", text = ""): HTMLElementTagNameMap[K] {
    const node = document.createElement(tag);
    node.className = className;
    node.textContent = text;
    return node;
}

export function button(text: string, click: () => void, className = ""): HTMLButtonElement {
    const node = element("button", className, text);
    node.type = "button";
    node.onclick = click;
    return node;
}
