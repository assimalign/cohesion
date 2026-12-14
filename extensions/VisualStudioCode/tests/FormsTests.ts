import * as assert from "node:assert/strict";
import { test } from "node:test";
import { validate } from "../src/views/forms";
import type { FormField } from "../src/host/protocol";

const name: FormField = { id: "name", kind: "text", required: true, label: "Name" };
const count: FormField = { id: "n", kind: "number", required: false, label: "Count" };

test("Validate_RequiredValueMissing_ShouldIdentifyControl", () => {
    const result = validate([count, name], ["", ""]);

    assert.deepEqual(result, { index: 1, error: "Name is required." });
});

test("Validate_MixedFields_ShouldPreserveTypesAndOmitUnsetOptionalFields", () => {
    const fields: FormField[] = [
        name, count,
        { id: "details", kind: "multiline", required: false, label: "Details" },
        { id: "enabled", kind: "boolean", required: true, label: "Enabled" },
        { id: "mode", kind: "choice", required: true, label: "Mode", choices: ["A", "B"] }
    ];

    const result = validate(fields, ["  test  ", "2.5e1", "", false, "B"]);

    assert.ok("args" in result);
    assert.deepEqual({ ...result.args }, { name: "  test  ", n: 25, enabled: false, mode: "B" });
});

test("Validate_InvalidNumberOrChoice_ShouldRefuseSubmission", () => {
    for (const input of [" ", "0x12", "12.5x", "Infinity", "1e500"]) {
        assert.deepEqual(validate([count], [input]), { index: 0, error: "Enter a number for Count." });
    }
    const choice: FormField = { ...name, kind: "choice", choices: ["A", "B"] };
    assert.ok("error" in validate([choice], ["C"]));
    assert.ok("error" in validate([name], [{}]));
});
