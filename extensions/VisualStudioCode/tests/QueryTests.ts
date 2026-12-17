import * as assert from "node:assert/strict";
import { test } from "node:test";
import { Documents, Locations, queryName, queryRequest } from "../src/query/query";

const target = { toolId: "tool", language: "sql", targetNodeId: "id:1", label: "sample" };

test("Documents_SaveAndClose_ShouldTrackOnlyOriginalBinding", () => {
    const docs = new Documents();
    docs.bind("untitled:a", target);
    docs.bind("untitled:b", { ...target });

    docs.move("untitled:a", "file:a");
    docs.close("untitled:a");

    assert.equal(docs.get("untitled:a"), undefined);
    assert.equal(docs.get("file:a"), target);
    assert.equal(docs.source(target), "file:a");
    docs.close("file:a");
    assert.equal(docs.source(target), undefined);
    docs.clear();
    assert.equal(docs.get("untitled:b"), undefined);
});

test("QueryName_HostLabel_ShouldStayWithinOnePathComponent", () => {
    assert.equal(queryName("sample", "sql", 1), "sample 1.csql");
    assert.equal(queryName("../abc", "gql", 2), "___abc 2.cgql");
    assert.equal(queryName("orders", "http", 4), "orders 4.chttp");
    assert.equal(queryName("", "oql", 3), "Query 3.coql");
});

test("QueryRequest_EmptySelection_ShouldSendCaret", () => {
    const text = "SELECT 42";
    assert.deepEqual(queryRequest(target, text, 3, 3), { text, language: "sql", targetNodeId: "id:1", selectionStart: 3, selectionEnd: 3 });
});

test("QueryRequest_Selection_ShouldKeepFullTextAndHalfOpenUtf16Bounds", () => {
    const text = "--🌳\r\nSELECT 42;";
    const request = queryRequest(target, text, text.indexOf("SELECT"), text.length);
    assert.deepEqual(request, { text, language: "sql", targetNodeId: "id:1", selectionStart: 6, selectionEnd: 16 });
});

test("Locations_Diagnostics_ShouldMapSnapshotOffsetsAndOmitStatusAndInvalidRanges", () => {
    const positions = new Locations("🌳\r\nxx\ry\nz");
    const range = { start: 5, end: 10 };
    const diagnostics = positions.diagnostics({ id: "p", title: "result", views: [
        { kind: "messages", items: [
            { severity: "error", text: "bad", range },
            { severity: "warning", text: "warn", range: { start: 2, end: 2 } },
            { severity: "info", text: "done", range },
            { severity: "error", text: "missing" },
            { severity: "error", text: "past end", range: { start: 3, end: 11 } }
        ] }
    ] });

    assert.equal(positions.label(range), "Ln 2, Col 2");
    assert.equal(diagnostics.length, 2);
    assert.deepEqual(diagnostics[0].range, { start: { line: 1, character: 1 }, end: { line: 3, character: 1 } });
    assert.equal(diagnostics[1].range.start.character, 2);
    assert.equal(diagnostics[1].severity, "warning");
});

test("Locations_ContainingRanges_ShouldKeepOnlyThePreciseDiagnostic", () => {
    const text = "SELECT 1;\nSELECT FROM;";
    const from = text.indexOf("FROM");
    const end = from + "FROM".length;
    const positions = new Locations(text);
    const diagnostics = positions.diagnostics({ id: "p", title: "result", views: [
        { kind: "messages", items: [
            { severity: "error", text: "First error", range: { start: 10, end: text.length } },
            { severity: "error", text: "Second error", range: { start: from, end: text.length } }
        ] },
        { kind: "messages", items: [
            { severity: "warning", text: "Third error", range: { start: from, end } }
        ] }
    ] });

    assert.deepEqual(diagnostics, [{
        severity: "warning", text: "Third error",
        range: { start: { line: 1, character: 7 }, end: { line: 1, character: 11 } }
    }]);
});

test("Locations_WithoutStrictlyContainedDiagnostic_ShouldKeepStatementFailure", () => {
    const positions = new Locations("SELECT 1;\nSELECT FROM;");
    const statement = { start: 10, end: 22 };
    const diagnostics = positions.diagnostics({ id: "p", title: "result", views: [
        { kind: "messages", items: [
            { severity: "error", text: "Statement failed", range: statement },
            { severity: "warning", text: "Same range", range: { ...statement } },
            { severity: "warning", text: "Overlapping range", range: { start: 8, end: 18 } },
            { severity: "info", text: "Info inside range", range: { start: 17, end: 21 } },
            { severity: "error", text: "No range" }
        ] }
    ] });

    assert.deepEqual(diagnostics.map(item => item.text), ["Statement failed", "Same range", "Overlapping range"]);
    assert.equal(diagnostics[0].range.start.line, 1);
});

test("Documents_BindMoveCloseAndClear_ShouldNotifyHostInOrderWithoutLabels", () => {
    const messages: unknown[] = [];
    const docs = new Documents((method, params) => messages.push([method, params]));
    const binding = { toolId: "tool", language: "sql", targetNodeId: "id:1" };
    docs.bind("untitled:a", target);
    docs.move("untitled:a", "file:///a%20b.csql");
    docs.close("untitled:a");
    docs.bind("untitled:b", { ...target });
    docs.close("untitled:b");
    docs.clear();
    assert.deepEqual(messages, [
        ["cohesion/document/bind", { uri: "untitled:a", ...binding }],
        ["cohesion/document/unbind", { uri: "untitled:a" }],
        ["cohesion/document/bind", { uri: "file:///a%20b.csql", ...binding }],
        ["cohesion/document/bind", { uri: "untitled:b", ...binding }],
        ["cohesion/document/unbind", { uri: "untitled:b" }],
        ["cohesion/document/unbind", { uri: "file:///a%20b.csql" }]
    ]);
});
