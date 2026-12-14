import type { ToolAction, ToolNode, TreeChanged, TreeChildren } from "../host/protocol";

const icons = new Map(Object.entries({
    database: "database", table: "table", view: "eye", folder: "folder",
    collection: "files", graph: "type-hierarchy", key: "key", container: "package",
    blob: "file", connection: "plug",
    column: "symbol-field", "column.key": "key",
    "key.primary": "key", "key.foreign": "link", "key.unique": "verified",
    index: "list-tree", constraint: "checklist", sequence: "list-ordered",
    function: "symbol-function", type: "symbol-type-parameter", label: "tag", relationship: "arrow-right",
    "model.sql": "server", "model.documents": "file-code", "model.graph": "git-merge",
    "model.keyvalue": "key", "model.blob": "archive",
    local: "device-desktop", running: "server-process",
    refresh: "refresh", info: "info", lock: "lock", upload: "cloud-upload"
}));

export function icon(id: string): string {
    return icons.get(id) ?? "symbol-misc";
}

export function actions(node: ToolNode): ToolAction[] {
    return [...node.actions].sort((a, b) => Number(b.isDefault) - Number(a.isDefault));
}

export function item(node: ToolNode) {
    return {
        label: node.label,
        description: node.description,
        icon: icon(node.icon),
        contextValue: node.actions.some(action => action.isDefault) ? "default"
            : node.actions.length ? "actions" : "passive",
        expandable: node.hasChildren
    };
}

// Only expanded branches are fetched. VS Code preserves expansion across refreshes
// by TreeItem.id. Keep object identity for siblings outside the changed branch.
export class Branches {
    private readonly nodes = new Map<string, ToolNode>();
    private readonly parents = new WeakMap<ToolNode, ToolNode | undefined>();
    private readonly children = new Map<ToolNode | undefined, ToolNode[]>();
    private readonly pending = new Map<ToolNode | undefined, Promise<ToolNode[]>>();

    constructor(readonly toolId: string, private readonly load: (query: TreeChildren) => Promise<ToolNode[]>) {}

    find(id: string): ToolNode | undefined {
        return this.nodes.get(id);
    }

    getParent(node: ToolNode): ToolNode | undefined {
        return this.parents.get(node);
    }

    async getChildren(parent?: ToolNode): Promise<ToolNode[]> {
        if (parent && this.find(parent.id) !== parent) {
            return [];
        }
        const existing = this.children.get(parent) ?? this.pending.get(parent);
        if (existing) {
            return existing;
        }
        const request = this.load({ toolId: this.toolId, parent: parent?.id }).then(nodes => {
            if (this.pending.get(parent) !== request) {
                // Discovery can invalidate an expansion before its first reply.
                // Join the new load, or stop if the parent itself disappeared.
                return this.getChildren(parent);
            }
            for (const node of nodes) {
                this.parents.set(node, parent);
                this.nodes.set(node.id, node);
            }
            this.children.set(parent, nodes);
            return nodes;
        }).finally(() => {
            if (this.pending.get(parent) === request) {
                this.pending.delete(parent);
            }
        });
        this.pending.set(parent, request);
        return request;
    }

    refresh(change: TreeChanged, fire: (node?: ToolNode) => void): void {
        const parent = change.nodeId === null ? undefined : this.find(change.nodeId);
        if (change.toolId !== this.toolId || (change.nodeId !== null && !parent)) {
            return;
        }
        this.forget(parent);
        fire(parent);
    }

    private forget(parent?: ToolNode): void {
        for (const child of this.children.get(parent) ?? []) {
            this.forget(child);
            this.nodes.delete(child.id);
        }
        this.children.delete(parent);
        this.pending.delete(parent);
    }
}
