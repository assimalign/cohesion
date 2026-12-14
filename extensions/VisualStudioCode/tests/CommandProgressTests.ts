import * as assert from "node:assert/strict";
import { test } from "node:test";
import { withCommandProgress, type ReportProgress } from "../src/commandProgress";
import type { ProgressNotification } from "../src/host/protocol";

test("CommandProgress_QuickReply_ShouldLeaveNotificationClosed", async context => {
    context.mock.timers.enable({ apis: ["setTimeout"] });
    const show = context.mock.fn();
    const result = withCommandProgress(
        () => new Promise<string>(resolve => setTimeout(() => resolve("picker"), 499)), show);

    await Promise.resolve();
    context.mock.timers.tick(499);
    assert.equal(await result, "picker");
    context.mock.timers.tick(1);

    assert.equal(show.mock.callCount(), 0);
});

test("CommandProgress_SlowReply_ShouldOpenAt500MillisecondsAndReturnTheCancellationResult", async context => {
    context.mock.timers.enable({ apis: ["setTimeout"] });
    let cancel: AbortController | undefined;
    let progress: Promise<void> | undefined;
    const show = context.mock.fn((work: (report: ReportProgress) => Promise<void>, controller: AbortController) => {
        cancel = controller;
        progress = work(() => {});
    });
    let reply: (value: string) => void = () => { assert.fail("Request has not started"); };
    let requestedCancellation: AbortSignal | undefined;
    const result = withCommandProgress((_report, signal) => {
        requestedCancellation = signal;
        return new Promise<string>(resolve => { reply = resolve; });
    }, show);

    await Promise.resolve();
    context.mock.timers.tick(499);
    assert.equal(show.mock.callCount(), 0);
    context.mock.timers.tick(1);
    assert.equal(show.mock.callCount(), 1);
    assert.ok(cancel && requestedCancellation);
    cancel.abort();
    assert.ok(requestedCancellation.aborted);
    reply("Stopped after one file");

    assert.equal(await result, "Stopped after one file");
    await progress;
});

test("CommandProgress_EarlyUpdate_ShouldOpenImmediatelyAndReuseTheNotification", async context => {
    context.mock.timers.enable({ apis: ["setTimeout"] });
    const updates: ProgressNotification[] = [];
    let progress: Promise<void> | undefined;
    const show = context.mock.fn((work: (report: ReportProgress) => Promise<void>) => {
        progress = work(update => updates.push(update));
    });
    const first = { id: 1, completed: 1 };
    const latest = { id: 1, completed: 5 };
    let report: ReportProgress | undefined;
    let reply: (value: string) => void = () => { assert.fail("Request has not started"); };
    const result = withCommandProgress(update => {
        report = update;
        report(first);
        return new Promise<string>(resolve => { reply = resolve; });
    }, show);

    await Promise.resolve();
    assert.equal(show.mock.callCount(), 1);
    context.mock.timers.tick(500);
    assert.ok(report);
    report(latest);
    reply("uploaded");

    assert.equal(await result, "uploaded");
    await progress;
    assert.equal(show.mock.callCount(), 1);
    assert.deepEqual(updates, [first, latest]);
});
