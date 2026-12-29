import js from "@eslint/js"
import unicorn from "eslint-plugin-unicorn"
import globals from "globals"
import { builtinModules, createRequire } from "node:module"
import tseslint from "typescript-eslint"
import boundaryManifest from "./boundary-manifest.json" with { type: "json" }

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

// Build the Node builtin guard from `builtinModules` instead of only the
// `node:` prefix, so `import fs from "fs"` and `import { join } from "path"`
// are rejected alongside their `node:`-prefixed forms. The guard is an
// anchored regular expression over the literal specifier, so only an exact
// builtin name or one of its subpaths matches. A glob pattern list would be
// matched segment-wise and would also reject a clean relative import such as
// `./fs` or a scoped package such as `@scope/fs` whose basename happens to
// collide with a builtin.
const nodeBuiltinSpecifiers = [
    ...new Set(builtinModules.map((name) => (name.startsWith("node:") ? name.slice("node:".length) : name))),
].sort()

/**
 * @param {string} value
 * @returns {string}
 */
const escapeRegExp = (value) => value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")
// esquery regex literals are slash-delimited, so every literal slash in the
// generated source must be escaped before it is embedded in a selector.
/**
 * @param {string} source
 * @returns {string}
 */
const esqueryRegExp = (source) => `/${source.replaceAll("/", "\\/")}/`

const builtinValuePattern = esqueryRegExp(
    `^(?:node:)?(?:${nodeBuiltinSpecifiers.map(escapeRegExp).join("|")})(?:/.*)?$`,
)
const hostValuePattern = esqueryRegExp("^(?:@opencode(?:/.*)?|@opentui(?:/.*)?|effect(?:/.*)?|solid-js(?:/.*)?)$")

const nodeBuiltinImportMessage =
    "Pure core modules must not import or re-export Node builtins. Put the effect behind an adapter port."
const hostImportMessage =
    "Pure core modules must not import or re-export host, UI, or framework packages. Inject the behavior instead."

// Static imports and re-exports carry their specifier as a Literal child, so
// the same anchored value patterns used for dynamic imports reject the exact
// builtin or host package without basename matching.
const staticSpecifierBans = ["ImportDeclaration", "ExportNamedDeclaration", "ExportAllDeclaration"].flatMap((node) => [
    {
        selector: `${node} > Literal[value=${builtinValuePattern}]`,
        message: nodeBuiltinImportMessage,
    },
    {
        selector: `${node} > Literal[value=${hostValuePattern}]`,
        message: hostImportMessage,
    },
])

const dynamicImportBans = [
    {
        selector: `ImportExpression > Literal[value=${builtinValuePattern}]`,
        message:
            "Pure core modules must not import Node builtins, statically or dynamically. Put the effect behind an adapter port.",
    },
    {
        selector: `ImportExpression > Literal[value=${hostValuePattern}]`,
        message:
            "Pure core modules must not import host, UI, or framework packages, statically or dynamically. Inject the behavior instead.",
    },
]

const ambientEffectBans = [
    {
        selector: "MemberExpression[object.name='globalThis']",
        message: "Pure core modules must not reach through globalThis; inject the ambient capability as a port.",
    },
    {
        selector: "MemberExpression[object.name='Date'][property.name='now']",
        message: "Pure core modules must not read ambient time; inject a clock.",
    },
    {
        selector: "MemberExpression[object.name='Math'][property.name='random']",
        message: "Pure core modules must not use ambient randomness; inject a random source.",
    },
    {
        selector: "NewExpression[callee.name='Date'][arguments.length=0]",
        message: "Pure core modules must not read ambient time; inject a clock.",
    },
]

// The pure-core rule set is exported so boundary-guard.test.ts can drive the
// exact production rules through ESLint's public Linter interface and prove
// which specifiers are rejected.
/** @type {import("eslint").Linter.RulesRecord} */
export const pureCoreBoundaryRules = {
    "no-restricted-globals": [
        "error",
        {
            name: "process",
            message: "Pure core modules must not read ambient process state; inject it.",
        },
        {
            name: "console",
            message: "Pure core modules must not write to the console; return the result instead.",
        },
        {
            name: "fetch",
            message: "Pure core modules must not perform network I/O; call an adapter port.",
        },
        {
            name: "setTimeout",
            message: "Pure core modules must not schedule timers; inject a clock or scheduler.",
        },
        {
            name: "setInterval",
            message: "Pure core modules must not schedule timers; inject a clock or scheduler.",
        },
    ],
    "no-restricted-syntax": ["error", ...staticSpecifierBans, ...dynamicImportBans, ...ambientEffectBans],
}

const jsFiles = ["**/*.js", "**/*.jsx", "**/*.mjs", "**/*.cjs"]
const strictTsFiles = [
    "src/config-acceptance.ts",
    "src/engine.ts",
    "src/fleet-guard.ts",
    "src/fleet-state.ts",
    "src/glossary-view.ts",
    "src/loop-policy.ts",
    "src/loop-reattach.ts",
    "src/loop-restart.ts",
    "src/loop-session.ts",
    "src/loop-stall.ts",
    "src/opencode-overrides.ts",
    "src/plugin-log.ts",
    "src/ports.ts",
    "src/public-copy.ts",
    "src/resume-notice.ts",
    "src/rpc.ts",
    "src/server.ts",
    "src/session-liveness.ts",
    "src/version-label.ts",
    "src/version.ts",
    "test/coverage-merge.test.ts",
    "test/e2e/harness.test.tsx",
    "test/e2e/harness/plugin-host-server.ts",
    "test/e2e/fixtures/socket-peer.ts",
    "test/e2e/fixtures/tui-host.tsx",
    "test/e2e/fixtures/opencode-host/host.d.ts",
]
const strictJsFiles = [
    "eslint.config.js",
    "gui/host.js",
    "gui/init.js",
    "scripts/coverage-merge.mjs",
    "scripts/gen-log-catalog.mjs",
    "test/e2e/fixtures/plugin-host.js",
    "test/e2e/fixtures/fake-browser.cjs",
    "test/e2e/fixtures/opencode-host/build.mjs",
    "test/e2e/fixtures/opencode-host/host-entry.jsx",
    "test/e2e/fixtures/opencode-host/slot-provider.jsx",
    "test/e2e/run-visual-regression.mjs",
]
const strictFiles = [...strictTsFiles, ...strictJsFiles]

export default tseslint.config(
    {
        ignores: ["node_modules/**", "coverage/**"],
    },
    js.configs.recommended,
    ...tseslint.configs.recommended,
    {
        files: ["src/**/*.{ts,tsx}", "test/**/*.{ts,tsx}", "vitest.config.ts"],
        languageOptions: {
            globals: {
                ...globals.node,
            },
            parserOptions: {
                projectService: {
                    allowDefaultProject: ["gui/host.js", "gui/init.js"],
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
            // Type-aware rules that catch real defects without relying on the
            // partially untyped OpenCode host boundary. The full
            // `recommendedTypeChecked` preset is intentionally not enabled
            // across product code:
            // @opencode/plugin references theme types from a package it does not
            // ship, so `no-unsafe-*` would report false positives across the UI.
            "@typescript-eslint/await-thenable": "error",
            "@typescript-eslint/no-floating-promises": "error",
            "@typescript-eslint/no-misused-promises": "error",
            "@typescript-eslint/no-unnecessary-type-assertion": "error",
            "@typescript-eslint/no-base-to-string": "error",
        },
    },
    {
        // node:test and Vitest register promise-returning tests at module scope;
        // the runners own those promises, so the generic floating-promise rule
        // cannot distinguish them from an ignored production promise.
        files: ["test/**/*.{ts,tsx}"],
        rules: {
            "@typescript-eslint/no-floating-promises": "off",
        },
    },
    {
        // Strict type-aware analysis is an additive overlay on the exact files
        // already cleaned to this profile. Broaden these lists as inventory
        // cleanup lands; do not apply the strict presets to the whole tree.
        files: strictTsFiles,
        extends: [tseslint.configs.strictTypeChecked, tseslint.configs.stylisticTypeChecked],
        languageOptions: {
            globals: {
                ...globals.node,
            },
            parserOptions: {
                projectService: {
                    allowDefaultProject: ["gui/host.js", "gui/init.js"],
                },
                tsconfigRootDir: import.meta.dirname,
            },
        },
        rules: {
            "@typescript-eslint/no-unused-vars": [
                "error",
                {
                    argsIgnorePattern: "^_",
                    caughtErrorsIgnorePattern: "^_",
                    destructuredArrayIgnorePattern: "^_",
                },
            ],
            "@typescript-eslint/no-implied-eval": "error",
        },
    },
    {
        files: jsFiles,
        languageOptions: {
            parser: tseslint.parser,
        },
        plugins: {
            "@typescript-eslint": tseslint.plugin,
        },
    },
    {
        // Typed JavaScript analysis stays on the exact cleaned fixture and
        // helper list; the wider JS inventory is not type-checked by ESLint.
        files: strictJsFiles,
        languageOptions: {
            parser: tseslint.parser,
            parserOptions: {
                projectService: {
                    allowDefaultProject: ["gui/host.js", "gui/init.js"],
                },
                tsconfigRootDir: import.meta.dirname,
            },
        },
        plugins: {
            "@typescript-eslint": tseslint.plugin,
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
            "no-implied-eval": "error",
        },
    },
    {
        // The Psychoscript GUI modules are zero-build CommonJS outside the
        // TypeScript project. Only their existing literal require specifiers
        // are allowed; any new or non-literal require still fails the rule.
        files: ["gui/host.js"],
        languageOptions: {
            globals: {
                module: "writable",
                require: "readonly",
            },
        },
        rules: {
            "@typescript-eslint/no-require-imports": ["error", { allow: ["^\\./view$"] }],
        },
    },
    {
        files: ["gui/init.js"],
        languageOptions: {
            globals: {
                module: "writable",
                require: "readonly",
                task: "readonly",
            },
        },
        rules: {
            "@typescript-eslint/no-require-imports": [
                "error",
                {
                    allow: [
                        "^@opencode/plugin$",
                        "^@opencode/ui$",
                        "^\\./bridge$",
                        "^\\./board-controller$",
                        "^\\./board-model$",
                        "^\\./host$",
                        "^\\./shell$",
                    ],
                },
            ],
        },
    },
    {
        files: strictFiles,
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
    {
        files: ["test/e2e/fixtures/fake-browser.cjs"],
        languageOptions: {
            sourceType: "commonjs",
            globals: {
                ...globals.node,
            },
        },
    },
    {
        // The fixture host runs as a classic browser script served by the test
        // harness; it uses real browser globals and no module syntax.
        files: ["test/e2e/fixtures/plugin-host.js"],
        languageOptions: {
            sourceType: "script",
            globals: {
                ...globals.browser,
            },
        },
    },
    {
        files: [
            "eslint.config.js",
            "scripts/**/*.mjs",
            "test/e2e/fixtures/opencode-host/build.mjs",
            "test/e2e/fixtures/opencode-host/host-entry.jsx",
            "test/e2e/fixtures/opencode-host/slot-provider.jsx",
            "test/e2e/run-visual-regression.mjs",
        ],
        languageOptions: {
            sourceType: "module",
            globals: {
                ...globals.node,
            },
        },
    },
    {
        files: ["test/e2e/fixtures/opencode-host/build.mjs"],
        languageOptions: {
            globals: {
                ...globals.node,
                Bun: "readonly",
            },
        },
    },
    {
        // DIP boundary guard: the pure core modules listed in boundary-manifest.json
        // make decisions and shape view models. They must not import Node, host, UI,
        // or framework packages and must not touch effectful globals. I/O belongs in
        // the adapters listed in the manifest; core code receives a port instead.
        files: boundaryManifest.pureCore,
        rules: pureCoreBoundaryRules,
    },
)
