import js from "@eslint/js"
import { defineConfig } from "eslint/config"
import security from "eslint-plugin-security"
import unicorn from "eslint-plugin-unicorn"
import globals from "globals"
import tseslint from "typescript-eslint"

export default defineConfig(
    {
        ignores: ["node_modules/**", "coverage/**"],
    },
    js.configs.recommended,
    ...tseslint.configs.recommended,
    {
        files: ["src/**/*.ts", "test/**/*.ts", "eslint.config.js"],
        extends: [tseslint.configs.strictTypeChecked, tseslint.configs.stylisticTypeChecked],
        languageOptions: {
            globals: {
                ...globals.node,
            },
            parserOptions: {
                projectService: {
                    allowDefaultProject: ["eslint.config.js"],
                },
                tsconfigRootDir: import.meta.dirname,
            },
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
            eqeqeq: ["error", "smart"],
            "@typescript-eslint/await-thenable": "error",
            "@typescript-eslint/no-floating-promises": "error",
            "@typescript-eslint/no-misused-promises": "error",
            "@typescript-eslint/no-unnecessary-type-assertion": "error",
            "@typescript-eslint/no-base-to-string": "error",
            "@typescript-eslint/no-implied-eval": "error",
        },
    },
    {
        files: ["eslint.config.js"],
        languageOptions: {
            sourceType: "module",
            globals: {
                ...globals.node,
            },
        },
    },
    {
        files: ["src/**/*.ts", "test/**/*.ts", "eslint.config.js"],
        plugins: {
            security,
            unicorn,
        },
        rules: {
            complexity: ["error", 15],
            "max-depth": ["error", 4],
            "no-eval": "error",
            "no-new-func": "error",
            "security/detect-non-literal-require": "error",
            "unicorn/no-useless-spread": "error",
            "unicorn/prefer-set-has": "error",
        },
    },
)
