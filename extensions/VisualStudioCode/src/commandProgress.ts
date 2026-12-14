import type { ProgressNotification } from "./host/protocol";

export type ReportProgress = (update: ProgressNotification) => void;

export async function withCommandProgress<T>(
    request: (report: ReportProgress, cancelAndWait: AbortSignal) => Promise<T>,
    showProgress: (work: (report: ReportProgress) => Promise<void>, cancel: AbortController) => void
): Promise<T> {
    const cancel = new AbortController();
    let report: ReportProgress | undefined;
    let latest: ProgressNotification | undefined;
    let timer: ReturnType<typeof setTimeout> | undefined = setTimeout(start, 500);

    function start() {
        if (timer === undefined) {
            return;
        }
        clearTimeout(timer);
        timer = undefined;
        showProgress(async progress => {
            report = progress;
            if (latest) {
                report(latest);
            }
            await result.catch(() => undefined);
        }, cancel);
    }

    // Set up the reply promise before the request can report progress.
    const result = Promise.resolve().then(() => request(update => {
        if (report) {
            report(update);
        } else {
            latest = update;
            start();
        }
    }, cancel.signal));

    try {
        return await result;
    } finally {
        clearTimeout(timer);
    }
}
