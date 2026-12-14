import * as assert from "node:assert/strict";
import { test } from "node:test";
import type { ToolNode } from "../src/host/protocol";
import { actions, Branches, item } from "../src/tree/tree";
import { detailRows } from "../src/web/details";

const root: ToolNode = {
    kind: "node", id: "abc:/root", context: "schema", label: "Root", icon: "folder",
    description: "Details", hasChildren: true, actions: [
        { id: "one", title: "Inspect", icon: "info", isDefault: false, invokesCommand: false },
        { id: "two", title: "Open", icon: "view", isDefault: true, invokesCommand: true }
    ]
};

test("Item_WithActions_ShouldPreserveHostLabelAndOfferDefaultFirst", () => {
    assert.deepEqual(item(root), {
        label: "Root", icon: "folder", description: "Details", expandable: true, contextValue: "default"
    });
    assert.deepEqual(actions(root).map(a => a.id), ["two", "one"]);
    assert.equal(root.actions[0].id, "one");
    assert.equal(item({ ...root, actions: [root.actions[0]] }).contextValue, "actions");
});

test("Item_UnknownIconAndNoActions_ShouldFallBackToPassiveNode", () => {
    const leaf = item({ ...root, icon: "constructor", actions: [], hasChildren: false });
    assert.equal(leaf.icon, "symbol-misc");
    assert.equal(leaf.contextValue, "passive");
    assert.equal(leaf.expandable, false);
});

test("Item_DatabaseModelIcon_ShouldUseItsCodicon", () => {
    const modelIcons = {
        "model.sql": "server",
        "model.documents": "file-code",
        "model.graph": "git-merge",
        "model.keyvalue": "key",
        "model.blob": "archive"
    };
    for (const [id, codicon] of Object.entries(modelIcons)) {
        assert.equal(item({ ...root, icon: id }).icon, codicon, id);
    }
});

test("ModelIcon_Column_ShouldInheritTheDatabaseModelThroughFolders", async () => {
    const database = { ...root, icon: "model.sql" };
    const folder = { ...root, id: "tables" };
    const column = { ...root, id: "id", icon: "column", hasChildren: false };
    const tree = new Branches("test", async request => request.parent === undefined ? [database]
        : request.parent === database.id ? [folder] : [column]);

    await tree.getChildren();
    await tree.getChildren(database);
    await tree.getChildren(folder);

    assert.equal(tree.modelIcon(column), "model.sql");
    assert.equal(tree.modelIcon(database), "model.sql");
    assert.equal(tree.modelIcon(root), undefined);
});

test("Item_CatalogIcon_ShouldUseItsCodicon", () => {
    const catalogIcons = {
        column: "symbol-field", "column.key": "key",
        "key.primary": "key", "key.foreign": "link", "key.unique": "verified",
        index: "list-tree", constraint: "checklist", sequence: "list-ordered",
        function: "symbol-function", type: "symbol-type-parameter", label: "tag", relationship: "arrow-right"
    };
    for (const [id, codicon] of Object.entries(catalogIcons)) {
        assert.equal(item({ ...root, icon: id }).icon, codicon, id);
    }
});

test("DetailRows_WithCatalogProperties_ShouldKeepTheirOrderAndText", () => {
    const fields = [{ name: "Name", value: "Root" }, { name: "Type", value: "schema" }];
    const properties = [{ name: "Definition", value: 'SELECT "<title>"\nFROM t' }, { name: "Updatable", value: "No" }];

    assert.deepEqual(detailRows(root), fields);
    assert.deepEqual(detailRows({ ...root, properties }), [...fields, ...properties]);
});

test("Refresh_ChangedParent_ShouldDropOnlyCachedDescendants", async () => {
    const child = { ...root, id: "unrelated" };
    const calls: (string | undefined)[] = [];
    const tree = new Branches("test", async request => {
        calls.push(request.parent);
        return request.parent ? [child] : [root];
    });
    await tree.getChildren();
    await Promise.all([tree.getChildren(root), tree.getChildren(root)]);
    assert.equal(tree.getParent(child), root);

    tree.refresh({ toolId: "other", nodeId: null }, () => assert.fail());
    tree.refresh({ toolId: "test", nodeId: root.id }, node => assert.equal(node, root));

    assert.equal(tree.find(root.id), root);
    assert.equal(tree.find(child.id), undefined);
    await tree.getChildren(root);
    assert.deepEqual(calls, [undefined, root.id, root.id]);
});

test("Refresh_WhileLoading_ShouldJoinFreshRequestAndIgnoreLateChildren", async () => {
    let attempts = 0;
    const current = { ...root, id: "current" };
    const tree = new Branches("test", async () => ++attempts === 1 ? [root] : [current]);

    const pending = tree.getChildren();
    tree.refresh({ toolId: "test", nodeId: null }, node => assert.equal(node, undefined));
    const refreshed = tree.getChildren();

    assert.deepEqual(await pending, [current]);
    assert.deepEqual(await refreshed, [current]);
    assert.equal(tree.find(root.id), undefined);
    assert.equal(attempts, 2);
});

test("Refresh_RemovedAncestor_ShouldDiscardLateDescendants", async () => {
    const child = { ...root, id: "child" };
    const tree = new Branches("test", async request => request.parent ? [child] : [root]);
    await tree.getChildren();
    const pending = tree.getChildren(root);

    tree.refresh({ toolId: "test", nodeId: null }, () => undefined);

    assert.deepEqual(await pending, []);
    assert.equal(tree.find(child.id), undefined);
});

test("Collapse_ReloadableBranch_ShouldRefreshChildrenAndParentDetailsOnReopen", async () => {
    const folder = { ...root, description: undefined, reloadOnExpand: true };
    const leaf = { ...root, id: "field", hasChildren: false };
    let expansions = 0;
    const tree = new Branches("test", async request => {
        assert.equal(request.parent, undefined);
        return [folder];
    }, async request => {
        assert.equal(request.parent, folder.id);
        const count = expansions++;
        return { children: count ? [leaf] : [], parent: { ...folder, description: String(count),
            properties: [{ name: "Sampled documents", value: String(count) }] } };
    });
    await tree.getChildren();
    assert.deepEqual(await tree.getChildren(folder), []);
    assert.equal(tree.find(folder.id)?.description, "0");
    tree.collapse(folder, node => assert.equal(node, folder));
    assert.deepEqual(await tree.getChildren(folder), [leaf]);
    assert.equal(expansions, 2);
    assert.deepEqual(tree.find(folder.id)?.properties, [{ name: "Sampled documents", value: "1" }]);
});
