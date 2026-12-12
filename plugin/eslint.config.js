import js from "@eslint/js"
import prettier from "eslint-config-prettier"
import globals from "globals"
import { builtinModules, createRequire } from "node:module"
import tseslint from "typescript-eslint"

const require = createRequire(import.meta.url)
const boundaryManifest = require("./boundary-manifest.json")

// Build the Node builtin guard from `builtinModules` instead of only the
// `node:` prefix, so `import fs from "fs"` and `import { join } from "path"`
// are rejected alongside their `node:`-prefixed forms. Both a bare and a
// `node:`-prefixed pattern are generated, plus a one-level subpath pattern
// (`fs/*`) for entries such as `fs/promises`.
const nodeBuiltinSpecifiers = [
  ...new Set(
    builtinModules.map((name) => (name.startsWith("node:") ? name.slice("node:".length) : name)),
  ),
].sort()

const nodeBuiltinPatterns = [
  ...new Set(nodeBuiltinSpecifiers.flatMap((name) => [name, `${name}/*`, `node:${name}`, `node:${name}/*`])),
]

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

const nodeBuiltinImportGroup = {
  group: nodeBuiltinPatterns,
  message:
    "Pure core modules must not import Node I/O. Put the effect behind an adapter port.",
}

const hostImportGroup = {
  group: [
    "@opencode/*",
    "@opencode/*/*",
    "@opentui/*",
    "@opentui/*/*",
    "effect",
    "effect/*",
    "solid-js",
    "solid-js/*",
  ],
  message:
    "Pure core modules must not import host, UI, or framework packages. Inject the behavior instead.",
}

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
    // adapters listed in boundary-manifest.json (engine.ts, server.ts,
    // loading-log.ts, rpc.ts, gui-ipc.ts, version.ts, gui.tsx, and tui.tsx);
    // core code receives a port instead.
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
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [nodeBuiltinImportGroup, hostImportGroup],
        },
      ],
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
      "no-restricted-syntax": ["error", ...dynamicImportBans, ...ambientEffectBans],
    },
  },
)
