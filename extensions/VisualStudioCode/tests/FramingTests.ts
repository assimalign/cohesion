import * as assert from "node:assert/strict";
import { test } from "node:test";
import { frame, FrameReader } from "../src/host/framing";

test("Frame_MultibyteText_ShouldCountUtf8Bytes", () => {
    const bytes = frame({ text: "😀" });

    assert.equal(bytes.toString(), 'Content-Length: 15\r\n\r\n{"text":"😀"}');
});

test("Read_AdjacentFrames_ShouldHandleFragmentationAndExtraHeaders", () => {
    const bytes = Buffer.from(
        'Content-Type: application/json\r\ncontent-length:\t6 \r\n\r\n"😀"' +
        'Content-Length: 2\r\n\r\n{}Content-Length: 4\r\n\r\nnull');

    for (const size of [1, 3, bytes.length]) {
        const reader = new FrameReader();
        const messages: unknown[] = [];
        for (let i = 0; i < bytes.length; i += size) {
            messages.push(...reader.read(bytes.subarray(i, i + size)));
        }
        reader.end();

        assert.deepEqual(messages, ["😀", {}, null]);
    }
});

test("Read_InvalidHeaders_ShouldRejectMissingDuplicateOrUnsafeLengths", () => {
    for (const header of [
        "", "X: 2", "Content-Length: 2\r\nContent-length: 2",
        "Content-Length: 2\r\nX: é", "Content-Length: 2\r\nmalformed",
        "Content-Length: 2\n", "Content-Length: 2\r", "Content-Length: 2x",
        "Content-Length: -1", "Content-Length: 0", "Content-Length: 67108865"
    ]) {
        const bytes = Buffer.from(header + "\r\n\r\n{}");
        assert.throws(() => Array.from(new FrameReader().read(bytes)), header);
    }
    assert.throws(() => Array.from(new FrameReader().read(Buffer.alloc(8192, 65))), /8 KiB/);
});

test("Read_MalformedBody_ShouldRejectInvalidUtf8OrJson", () => {
    const prefix = Buffer.from('Content-Length: 3\r\n\r\n"');
    const bytes = Buffer.concat([prefix, Buffer.from([0xff, 34])]);

    assert.throws(() => Array.from(new FrameReader().read(bytes)), TypeError);
    const invalidJson = Buffer.from("Content-Length: 2\r\n\r\n{]");
    assert.throws(() => Array.from(new FrameReader().read(invalidJson)), SyntaxError);
});

test("End_IncompleteHeaderOrBody_ShouldDetectTruncation", () => {
    for (const chunk of ["Content-Length: 2\r", "Content-Length: 2\r\n\r\n{"]) {
        const reader = new FrameReader();
        assert.deepEqual(Array.from(reader.read(Buffer.from(chunk))), []);

        assert.throws(() => reader.end(), /Incomplete/);
    }
});
