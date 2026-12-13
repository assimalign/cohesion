import tseslint from "typescript-eslint";

export default [
    ...tseslint.configs.recommended,
    { rules: { "no-constant-binary-expression": "error", "no-fallthrough": "error" } }
];
