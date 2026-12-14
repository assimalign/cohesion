import type { QueryRequest, TextRange, ToolMessage, ToolPanel } from "../host/protocol";

export const languages = ["cohesion-sql", "cohesion-oql", "cohesion-gql"];

export interface Target {
    toolId: string;
    language: string;
    targetNodeId: string;
    label: string;
}

export class Documents {
    private readonly targets = new Map<string, Target>();

    bind(uri: string, target: Target): void {
        this.targets.set(uri, target);
    }

    get(uri: string): Target | undefined {
        return this.targets.get(uri);
    }

    // Identity distinguishes two editors bound to the same node.
    source(target: Target): string | undefined {
        for (const [uri, current] of this.targets) {
            if (current === target) {
                return uri;
            }
        }
    }

    move(from: string, to: string): void {
        const target = this.get(from);
        if (target) {
            this.targets.delete(from);
            this.targets.set(to, target);
        }
    }

    close(uri: string): void {
        this.targets.delete(uri);
    }

    clear(): void {
        this.targets.clear();
    }
}

export function queryName(label: string, language: string, index: number): string {
    const name = label.trim().slice(0, 80).replace(/[^\p{L}\p{N} _-]/gu, "_") || "Query";
    const extension = languages.includes("cohesion-" + language) ? ".c" + language : ".txt";
    return name + " " + index + extension;
}

export function queryRequest(target: Target, text: string, start: number, end: number): QueryRequest {
    const { language, targetNodeId } = target;
    return start === end ? { language, targetNodeId, text }
        : { language, targetNodeId, text, selectionStart: start, selectionEnd: end };
}

interface Position {
    line: number;
    character: number;
}

// The editor may have changed by the time the host replies. Resolve offsets
// against the exact submitted snapshot, preserving CRLF and UTF-16 code units.
export class Locations {
    private readonly starts = [0];
    private readonly length: number;

    constructor(text: string) {
        this.length = text.length;
        for (const match of text.matchAll(/\r\n?|\n/g)) {
            this.starts.push(match.index + match[0].length);
        }
    }

    private at(offset: number): Position {
        let low = 0;
        let high = this.starts.length;
        while (low + 1 < high) {
            const mid = (low + high) >>> 1;
            if (this.starts[mid] <= offset) {
                low = mid;
            } else {
                high = mid;
            }
        }
        return { line: low, character: offset - this.starts[low] };
    }

    range(range: TextRange) {
        if (range.start >= 0 && range.start <= range.end && range.end <= this.length) {
            return { start: this.at(range.start), end: this.at(range.end) };
        }
    }

    label(range: TextRange): string | undefined {
        const position = this.range(range)?.start;
        return position && `Ln ${position.line + 1}, Col ${position.character + 1}`;
    }

    diagnostics(panel: ToolPanel) {
        const mapped = (message: ToolMessage) => {
            const offsets = message.range;
            if (!offsets || message.severity === "info") {
                return [];
            }
            const range = this.range(offsets);
            return range ? [{ message, offsets, range }] : [];
        };
        const diagnostics = panel.views.flatMap(view => view.kind === "messages" ? view.items.flatMap(mapped) : []);
        const ordered = [...diagnostics].sort((a, b) => b.offsets.start - a.offsets.start || a.offsets.end - b.offsets.end);
        const containing = new Set<ToolMessage>();
        // Earlier entries start at or after this one. The earliest of their end
        // offsets is enough to detect containment, with equal ranges left intact.
        let earliestEnd: TextRange | undefined;
        for (const { message, offsets } of ordered) {
            if (!earliestEnd || offsets.end < earliestEnd.end) {
                earliestEnd = offsets;
            } else if (offsets.end > earliestEnd.end || offsets.start < earliestEnd.start) {
                containing.add(message);
            }
        }
        return diagnostics.filter(({ message }) => !containing.has(message))
            .map(({ message, range }) => ({ ...message, range }));
    }
}
