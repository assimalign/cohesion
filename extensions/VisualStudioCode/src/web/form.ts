import type { FormField, FormView } from "../host/protocol";
import { button, element, vscode } from "./dom";
import type { Update } from "./messages";

function control(field: FormField) {
    if (field.kind === "choice") {
        const select = element("select");
        select.add(new Option("", ""));
        for (const choice of field.choices ?? []) {
            select.add(new Option(choice, choice));
        }
        select.value = field.defaultValue ?? "";
        return select;
    }

    if (field.kind === "multiline") {
        const area = element("textarea");
        area.value = field.defaultValue ?? "";
        area.placeholder = field.hint ?? "";
        return area;
    }

    const input = element("input");
    if (field.kind === "boolean") {
        input.type = "checkbox";
        input.checked = field.defaultValue?.toLowerCase() === "true";
    } else if (field.kind === "password") {
        input.type = "password";
    } else {
        if (field.kind === "number") {
            input.inputMode = "decimal";
        }
        input.value = field.defaultValue ?? "";
        input.placeholder = field.hint ?? "";
    }
    return input;
}

export function renderForm(parent: HTMLElement, form: FormView) {
    const editor = element("form");
    editor.autocomplete = "off";
    editor.append(element("h1", "", form.title));
    const controls = form.fields.map((field, index) => {
        const input = control(field);
        input.id = "control-" + index;
        input.ariaRequired = String(field.required);
        const label = element("label", "", field.label);
        label.htmlFor = input.id;
        if (field.required) {
            label.append(element("span", "required", " *"));
        }
        const line = element("div", "field");
        if (field.kind === "boolean") {
            line.append(input, label);
        } else {
            editor.append(label);
            line.append(input);
        }
        if (field.kind === "filePath") {
            line.append(button("Browse…", () => vscode.postMessage({ type: "browse", index }), "secondary"));
        }
        editor.append(line);
        return input;
    });

    const actions = element("div", "actions");
    const submit = element("button", "", form.submitLabel || "Submit");
    submit.type = "submit";
    const cancel = () => vscode.postMessage({ type: "cancel" });
    actions.append(submit, button("Cancel", cancel, "secondary"));
    const error = element("div", "validation");
    error.role = "alert";
    error.id = "error";
    editor.append(error, actions);
    parent.replaceChildren(editor);
    controls[0]?.focus();

    editor.onkeydown = event => {
        if (event.key === "Escape") {
            cancel();
        }
    };
    editor.onsubmit = event => {
        event.preventDefault();
        submit.disabled = true;
        error.textContent = "";
        const values = controls.map(input => {
            input.ariaInvalid = null;
            input.removeAttribute("aria-describedby");
            return input instanceof HTMLInputElement && input.type === "checkbox" ? input.checked : input.value;
        });
        vscode.postMessage({ type: "submit", values });
    };
    return (message: Update) => {
        if (message.type === "path") {
            controls[message.index].value = message.path;
        } else if (message.type === "validation") {
            submit.disabled = false;
            error.textContent = message.error;
            if (message.index !== undefined) {
                const field = controls[message.index];
                field.ariaInvalid = "true";
                field.setAttribute("aria-describedby", error.id);
                field.focus();
            }
        }
    };
}
