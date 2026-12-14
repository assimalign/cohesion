import type { ToolNode, ToolProperty } from "../host/protocol";

export function detailRows(node: ToolNode): ToolProperty[] {
    return [
        { name: "Name", value: node.label },
        { name: "Type", value: node.context },
        ...(node.properties ?? [])
    ];
}
