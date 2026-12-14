import type { FormField } from "../host/protocol";

export interface FieldError {
    index: number;
    error: string;
}

// Only the original descriptor chooses field ids, allowed choices and JSON types.
export function validate(fields: FormField[], values: unknown[]): FieldError | { args: Record<string, unknown> } {
    const args: Record<string, unknown> = Object.create(null);
    for (const [index, field] of fields.entries()) {
        const value = values[index];
        if (field.kind === "boolean" && typeof value === "boolean") {
            args[field.id] = value;
        } else if (typeof value !== "string" || field.kind === "boolean") {
            return { index, error: `Invalid value for ${field.label}.` };
        } else if (value === "") {
            if (field.required) {
                return { index, error: `${field.label} is required.` };
            }
        } else if (field.kind === "number") {
            if (!/^[+-]?(?:\d+\.?\d*|\.\d+)(?:e[+-]?\d+)?$/i.test(value.trim()) || !Number.isFinite(Number(value))) {
                return { index, error: `Enter a number for ${field.label}.` };
            }
            args[field.id] = Number(value);
        } else if (field.kind === "choice" && !field.choices?.includes(value)) {
            return { index, error: `Select a value for ${field.label}.` };
        } else {
            args[field.id] = value;
        }
    }
    return { args };
}
