import js from "@eslint/js"
import prettier from "eslint-config-prettier"
import globals from "globals"
import { builtinModules, createRequire } from "node:module"
import tseslint from "typescript-eslint"

const require = createRequire(import.meta.url)
const boundaryManifest = require("./boundary-manifest.json")

// Build the Node builtin guard from `builtinModules` instead of only the
// `node:` prefix, so `import fs from "fs"` and `import { join } from "path"`
// are rejected alongside their `node:`-prefixed forms. The guard is an
// anchored regular expression over the literal specifier, so only an exact
// builtin name or one of its subpaths matches. A glob pattern list would be
// matched segment-wise and would also reject a clean relative import such as
// `./fs` or a scoped package such as `@scope/fs` whose basename happens to
// collide with a builtin.
const nodeBuiltinSpecifiers = [
  ...new Set(
    builtinModules.map((name) => (name.startsWith("node:") ? name.slice("node:".length) : name)),
  ),
].sort()

const escapeRegExp = (value) => value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")
// esquery regex literals are slash-delimited, so every literal slash in the
// generated source must be escaped before it is embedded in a selector.
const esqueryRegExp = (source) => `/${source.replaceAll("/", "\\/")}/`

const builtinValuePattern = esqueryRegExp(
  `^(?:node:)?(?:${nodeBuiltinSpecifiers.map(escapeRegExp).join("|")})(?:/.*)?$`,
)
const hostValuePattern = esqueryRegExp(
  "^(?:@opencode(?:/.*)?|@opentui(?:/.*)?|effect(?:/.*)?|solid-js(?:/.*)?)$",
)

const nodeBuiltinImportMessage =
  "Pure core modules must not import or re-export Node builtins. Put the effect behind an adapter port."
const hostImportMessage =
  "Pure core modules must not import or re-export host, UI, or framework packages. Inject the behavior instead."

// Static imports and re-exports carry their specifier as a Literal child, so
// the same anchored value patterns used for dynamic imports reject the exact
// builtin or host package without basename matching.
const staticSpecifierBans = ["ImportDeclaration", "ExportNamedDeclaration", "ExportAllDeclaration"]
  .flatMap((node) => [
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
    message:
      "Pure core modules must not reach through globalThis; inject the ambient capability as a port.",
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
  "no-restricted-syntax": [
    "error",
    ...staticSpecifierBans,
    ...dynamicImportBans,
    ...ambientEffectBans,
  ],
}

export default tseslint.config(
  {
    ignores: ["dist/**", "node_modules/**", "coverage/**"],
  },
  js.configs.recommended,
  ...tseslint.configs.recommended,
  prettier,
  {
    files: ["src/**/*.{ts,tsx}", "test/**/*.{ts,tsx}", "vitest.config.ts", "vite.config.ts"],
    languageOptions: {
      globals: {
        ...globals.node,
      },
      parserOptions: {
        projectService: true,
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
      // `recommendedTypeChecked` preset is intentionally not enabled:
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
    // DIP boundary guard: these so-called pure core modules make decisions and
    // shape view models. They must not import Node, host, UI, or framework
    // packages and must not touch effectful globals. I/O belongs in the
    // adapters listed in boundary-manifest.json (engine.ts, gui-attachments.ts,
    // gui-ipc.ts, gui-shell.ts, gui.tsx, loading-log.ts, ports.ts, rpc.ts,
    // server.ts, tui.tsx, and version.ts); core code receives a port instead.
    //
    // The classification lives in boundary-manifest.json so the ESLint config
    // and test/boundary-guard.test.ts share one source of truth. The manifest
    // is curated by hand: the plugin has no module-graph checker, so
    // classification cannot prove a module is effect-free. The meta-test
    // guarantees every src/*.ts and src/*.tsx file is listed as either pure
    // core or an explicit adapter, so a new module cannot silently skip the
    // guard; a reviewer must still confirm that a module added to the pure
    // list is actually effect-free. If a module needs I/O, list it as an
    // adapter and have it call a port.
    files: boundaryManifest.pureCore,
    rules: pureCoreBoundaryRules,
  },
)
