import js from "@eslint/js"
import unicorn from "eslint-plugin-unicorn"
import globals from "globals"
import { createRequire } from "node:module"
import tseslint from "typescript-eslint"

const require = createRequire(import.meta.url)

/**
 * @param {unknown} value
 * @returns {value is import("eslint").ESLint.Plugin}
 */
function isEslintPlugin(value) {
    return (
        typeof value === "object" &&
        value !== null &&
        "rules" in value &&
        typeof value.rules === "object" &&
        value.rules !== null
    )
}

/** @type {unknown} */
const securityModule = require("eslint-plugin-security")
if (!isEslintPlugin(securityModule)) throw new Error("eslint-plugin-security did not export an ESLint plugin")
const security = securityModule

export default tseslint.config(
    {
        ignores: ["node_modules/**", "coverage/**"],
    },
    js.configs.recommended,
    ...tseslint.configs.recommended,
    {
        files: ["src/**/*.ts", "test/**/*.ts"],
        extends: [tseslint.configs.strictTypeChecked, tseslint.configs.stylisticTypeChecked],
        languageOptions: {
            globals: {
                ...globals.node,
            },
            parserOptions: {
                projectService: true,
                tsconfigRootDir: import.meta.dirname,
            },
        },
        plugins: {
            security,
            unicorn,
        },
        rules: {
            "@typescript-eslint/consistent-type-imports": [
                "error",
                { prefer: "type-imports", fixStyle: "separate-type-imports" },
            ],
            "@typescript-eslint/no-unused-vars": [
                "error",
                {
                    argsIgnorePattern: "^_",
                    caughtErrorsIgnorePattern: "^_",
                    destructuredArrayIgnorePattern: "^_",
                },
            ],
            "@typescript-eslint/await-thenable": "error",
            "@typescript-eslint/no-floating-promises": "error",
            "@typescript-eslint/no-misused-promises": "error",
            "@typescript-eslint/no-unnecessary-type-assertion": "error",
            "@typescript-eslint/no-base-to-string": "error",
            "@typescript-eslint/no-implied-eval": "error",
            complexity: ["error", 15],
            "max-depth": ["error", 4],
            "no-eval": "error",
            "no-new-func": "error",
            "security/detect-non-literal-require": "error",
            "unicorn/no-useless-spread": "error",
            "unicorn/prefer-set-has": "error",
            eqeqeq: ["error", "smart"],
        },
    },
    {
        // node:test registers promise-returning tests at module scope; the
        // runner owns those promises, so the generic floating-promise rule
        // cannot distinguish them from an ignored production promise.
        files: ["test/**/*.ts"],
        rules: {
            "@typescript-eslint/no-floating-promises": "off",
        },
    },
    {
        files: ["eslint.config.js"],
        languageOptions: {
            sourceType: "module",
            parser: tseslint.parser,
            parserOptions: {
                projectService: {
                    allowDefaultProject: ["*.js"],
                },
                tsconfigRootDir: import.meta.dirname,
            },
            globals: {
                ...globals.node,
            },
        },
        plugins: {
            "@typescript-eslint": tseslint.plugin,
            security,
            unicorn,
        },
        rules: {
            "@typescript-eslint/await-thenable": "error",
            "@typescript-eslint/no-floating-promises": "error",
            "@typescript-eslint/no-misused-promises": "error",
            "@typescript-eslint/no-unsafe-argument": "error",
            "@typescript-eslint/no-unsafe-assignment": "error",
            "@typescript-eslint/no-unsafe-call": "error",
            "@typescript-eslint/no-unsafe-member-access": "error",
            "@typescript-eslint/no-unsafe-return": "error",
            "@typescript-eslint/no-unsafe-unary-minus": "error",
            "@typescript-eslint/no-implied-eval": "error",
            complexity: ["error", 15],
            "max-depth": ["error", 4],
            "no-eval": "error",
            "no-implied-eval": "error",
            "no-new-func": "error",
            "security/detect-non-literal-require": "error",
            "unicorn/no-useless-spread": "error",
            "unicorn/prefer-set-has": "error",
        },
    },
)
