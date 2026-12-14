import * as assert from "node:assert/strict";
import { test } from "node:test";
import { invalidParams, RpcError } from "../src/host/protocol";
import type { PanelRows, TableView } from "../src/host/protocol";
import { Results, tableJson } from "../src/views/results";

const actions = { form: () => undefined };

function sampleTable(): TableView {
    return {
        kind: "table", id: "t", totalRowCount: 3, hasMore: true,
        columns: [{ name: "count", typeName: "Int64", alignment: "right" }],
        rows: [["1"]]
    };
}

test("Show_RepeatedTitle_ShouldNumberRunsAndReplaceMatchingIdsInPlace", () => {
    const results = new Results();
    const panel = { id: "a", title: "sample", views: [] };
    results.show(panel, actions);
    results.show({ ...panel, id: "b" }, actions);
    results.show({ ...panel, id: "c", title: "sample (3)" }, actions);
    const replacement = { ...panel, views: [sampleTable()] };

    results.show(replacement, actions);
    assert.equal(results.selected?.panel, replacement);
    results.close(results.tabs[1]);
    results.show({ ...panel, id: "d" }, actions);

    assert.deepEqual(results.tabs.map(tab => tab.title), ["sample", "sample (3)", "sample (4)"]);
    results.close(results.tabs[2]);
    assert.equal(results.selected, results.tabs[1]);
    results.clear();
    results.show(panel, actions);
    assert.equal(results.selected?.title, "sample");
});

test("More_OverlappingAndLateRequests_ShouldAppendEachOffsetOnce", async () => {
    const results = new Results();
    const table = sampleTable();
    results.show({ id: "a", title: "sample", views: [table] }, actions);
    const calls: PanelRows[] = [];
    const fetch = async (request: PanelRows) => {
        calls.push(request);
        return { rows: [["2"]], totalRowCount: 3, hasMore: true };
    };
    const load = () => results.more(results.tabs[0], table, 1, fetch);

    await Promise.all([load(), load()]);
    await load();

    assert.deepEqual(calls, [{ panelId: "a", tableId: "t", offset: 1, count: 200 }]);
    assert.deepEqual(table.rows, [["1"], ["2"]]);
    assert.deepEqual(JSON.parse(tableJson(table)), [{ count: 1 }, { count: 2 }]);
});

test("More_NullCells_ShouldPreserveLiteralNullAndRebasePageIndices", async () => {
    const results = new Results();
    const table = sampleTable();
    table.columns = [{ name: "item", typeName: "String", alignment: "left" }];
    table.rows = [["NULL"]];
    results.show({ id: "a", title: "sample", views: [table] }, actions);
    const page = await results.more(results.tabs[0], table, 1, async () =>
        ({ rows: [["text"], ["NULL"]], nullCells: [1], totalRowCount: 3, hasMore: false }));
    assert.ok(page && "page" in page);
    assert.deepEqual(page.page.nullCells, [1]);
    assert.deepEqual(table.nullCells, [2]);
    assert.deepEqual(JSON.parse(tableJson(table)), [{ item: "NULL" }, { item: "text" }, { item: null }]);
});

test("More_ReplacedPanel_ShouldDiscardInFlightPage", async () => {
    const results = new Results();
    const original = sampleTable();
    const panel = { id: "a", title: "sample", views: [original] };
    results.show(panel, actions);

    const pending = results.more(results.tabs[0], original, 1, async () =>
        ({ rows: [["stale"]], totalRowCount: 2, hasMore: false }));
    results.show({ ...panel, views: [sampleTable()] }, actions);

    assert.equal(await pending, undefined);
    assert.deepEqual(original.rows, [["1"]]);
});

test("More_TruncatedTable_ShouldRespectRetentionAndHasMore", async () => {
    const results = new Results();
    const table = sampleTable();
    table.rows = Array.from({ length: 9999 }, () => ["1"]);
    results.show({ id: "a", title: "sample", views: [table] }, actions);

    await results.more(results.tabs[0], table, 9999, async request => {
        assert.equal(request.count, 1);
        return { rows: [["2"]], totalRowCount: 20_000, hasMore: false };
    });

    assert.equal(table.rows.length, 10_000);
    assert.equal(table.totalRowCount, 20_000);
    assert.equal(table.hasMore, false);
});

test("More_InvalidParams_ShouldExpireTableAndStopPaging", async () => {
    const results = new Results();
    const table = sampleTable();
    results.show({ id: "a", title: "sample", views: [table] }, actions);
    let calls = 0;
    const fetch = async () => {
        calls++;
        throw new RpcError(invalidParams, "Unknown table");
    };

    const result = await results.more(results.tabs[0], table, 1, fetch);

    assert.deepEqual(result, { expired: true });
    assert.equal(table.hasMore, false);
    assert.equal(results.isExpired(table), true);
    assert.deepEqual(table.rows, [["1"]]);
    assert.equal(await results.more(results.tabs[0], table, 1, fetch), undefined);
    assert.equal(calls, 1);
});

test("More_OtherFailure_ShouldKeepPagingAvailableForRetry", async () => {
    const results = new Results();
    const table = sampleTable();
    results.show({ id: "a", title: "sample", views: [table] }, actions);
    const page = { rows: [["2"], ["3"]], totalRowCount: 3, hasMore: false };

    const result = await results.more(results.tabs[0], table, 1, async () => {
        throw new RpcError(-32603, "Host is busy");
    });

    assert.deepEqual(result, { error: "Host is busy" });
    assert.equal(table.hasMore, true);
    assert.equal(results.isExpired(table), false);
    assert.deepEqual(await results.more(results.tabs[0], table, 1, async () => page), { page });
    assert.deepEqual(table.rows, [["1"], ["2"], ["3"]]);
});

test("TableJson_NumericTypes_ShouldPreserveEveryDigitInNumberTokens", () => {
    const table = sampleTable();
    const types = ["Int8", "Int16", "Int32", "Int64", "Float32", "Float64", "Decimal"];
    const values = ["-128", "32767", "2147483647", "9223372036854775807", "-0.25E+2", "1e-308", "123456.789012345678901"];
    table.columns = types.map(typeName => ({ name: typeName, typeName, alignment: "right" }));
    table.rows = [values];

    const json = tableJson(table);

    assert.equal(json, `[\n  {\n${types.map((type, i) => `    "${type}": ${values[i]}`).join(",\n")}\n  }\n]`);
});

test("TableJson_InvalidNumberText_ShouldKeepStrings", () => {
    const table = sampleTable();
    const values = ["NaN", "Infinity", "-Infinity", "MISSING", "+1", "01", ".5", "1.", " 1", "1\n", "0x10", ""];
    table.rows = values.map(value => [value]);

    const json = tableJson(table);

    assert.deepEqual(JSON.parse(json), values.map(count => ({ count })));
});

test("TableJson_BooleanColumn_ShouldConvertOnlyExactBooleanText", () => {
    const table = sampleTable();
    table.columns[0] = { name: "flag", typeName: "Boolean", alignment: "left" };
    table.rows = [["true"], ["false"], ["True"], ["FALSE"], ["1"], ["MISSING"]];

    const json = tableJson(table);

    assert.deepEqual(JSON.parse(json), [true, false, "True", "FALSE", "1", "MISSING"].map(flag => ({ flag })));
});

test("TableJson_NullMarker_ShouldStayLiteralForStringAndCharacter", () => {
    const table = sampleTable();
    const types = ["String", "Character", "Int64", "Boolean", "Json", "JsonBinary", "Date"];
    table.columns = types.map(typeName => ({ name: typeName, typeName, alignment: "left" }));
    table.rows = [types.map(() => "NULL")];

    const json = tableJson(table);

    assert.deepEqual(JSON.parse(json), [{
        String: "NULL", Character: "NULL", Int64: null, Boolean: null, Json: null, JsonBinary: null, Date: null
    }]);
});

test("TableJson_JsonTypes_ShouldEmbedOnlyValidObjectsAndArrays", () => {
    const table = sampleTable();
    table.columns = [
        { name: "document", typeName: "Json", alignment: "left" },
        { name: "binary", typeName: "JsonBinary", alignment: "left" }
    ];
    const values = ["42", "true", "null", '"text"', "text", "{bad}", "[1,]", "[1] trailing", "\u00a0[1]"];
    table.rows = [
        [' \n{\n  "n": 9223372036854775807\n} ', "[1, { \"active\": true }]"],
        ...values.map(value => [value, value])
    ];

    const json = tableJson(table);

    assert.match(json, /"n": 9223372036854775807\b/);
    const [structured, ...strings] = JSON.parse(json);
    assert.deepEqual(structured.binary, [1, { active: true }]);
    assert.deepEqual(strings, values.map(value => ({ document: value, binary: value })));
});

test("TableJson_DuplicateAndSpecialNames_ShouldKeepEveryCell", () => {
    const table = sampleTable();
    const column = table.columns[0];
    table.columns.push(
        column,
        { ...column, name: "__proto__", typeName: "String" },
        { ...column, name: 'quoted"name', typeName: "UInt64" }
    );
    table.rows = [["001", "NULL", "<script>\n", "123"]];

    const json = tableJson(table);

    assert.deepEqual(JSON.parse(json), [{ count: "001", "count (2)": null, ["__proto__"]: "<script>\n", 'quoted"name': "123" }]);
});
