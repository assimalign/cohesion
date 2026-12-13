// Keep these limits and the byte-counted wire format in sync with RpcFraming.
const maxHeaderBytes = 8192;
const maxBodyBytes = 64 * 1024 * 1024;
const cr = 13;
const lf = 10;

export function frame(message: object): Buffer {
    const body = Buffer.from(JSON.stringify(message));
    if (body.length > maxBodyBytes) {
        throw new Error("Request exceeds the Cohesion host's 64 MiB frame limit.");
    }
    const header = Buffer.from(`Content-Length: ${body.length}\r\n\r\n`);
    return Buffer.concat([header, body]);
}

function parseLength(header: string): number {
    let length = 0;
    for (const line of header.split("\r\n")) {
        const colon = line.indexOf(":");
        if (colon <= 0) {
            throw new Error("Invalid Cohesion frame header.");
        }
        if (line.slice(0, colon).toLowerCase() === "content-length") {
            const value = line.slice(colon + 1);
            if (length || !/^[ \t]*[0-9]+[ \t]*$/.test(value)) {
                throw new Error("Invalid or duplicate Content-Length.");
            }
            length = Number(value);
            if (length <= 0 || length > maxBodyBytes) {
                throw new Error("Invalid Cohesion frame length.");
            }
        }
    }
    if (!length) {
        throw new Error("Missing Content-Length.");
    }
    return length;
}

// A chunk can contain a fragment of a UTF-8 character or several complete frames.
// Allocate a body once, only after validating the entire header.
export class FrameReader {
    private readonly decoder = new TextDecoder("utf-8", { fatal: true });
    private readonly header = Buffer.allocUnsafe(maxHeaderBytes);
    private body?: Buffer;
    private used = 0;

    *read(chunk: Buffer): Generator<unknown> {
        let offset = 0;
        while (offset < chunk.length) {
            if (!this.body) {
                const byte = chunk[offset++];
                const followsCR = this.used > 0 && this.header[this.used - 1] === cr;
                if (byte > 127 || (byte === lf) !== followsCR) {
                    throw new Error("Invalid Cohesion frame header.");
                }
                this.header[this.used++] = byte;
                // Each LF must follow CR, so two LFs two bytes apart finish the header.
                if (byte === lf && this.used === 2) {
                    throw new Error("Missing Content-Length.");
                }
                if (byte === lf && this.header[this.used - 3] === lf) {
                    const length = parseLength(this.header.toString("ascii", 0, this.used - 4));
                    this.body = Buffer.allocUnsafe(length);
                    this.used = 0;
                } else if (this.used === maxHeaderBytes) {
                    throw new Error("Cohesion frame header exceeds 8 KiB.");
                }
                continue;
            }

            const copied = chunk.copy(this.body, this.used, offset);
            offset += copied;
            this.used += copied;
            if (this.used === this.body.length) {
                const body = this.body;
                this.body = undefined;
                this.used = 0;
                yield JSON.parse(this.decoder.decode(body));
            }
        }
    }

    end(): void {
        if (this.body || this.used) {
            throw new Error("Incomplete Cohesion frame.");
        }
    }
}
