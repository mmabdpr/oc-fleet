import js from "@eslint/js"
import prettier from "eslint-config-prettier"
import globals from "globals"
import tseslint from "typescript-eslint"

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
    // adapters (engine.ts, server.ts, loading-log.ts, rpc.ts, gui-ipc.ts,
    // version.ts, gui.tsx, and tui.tsx); core code receives a port instead.
    //
    // The file list is curated by hand because the plugin has no module-graph
    // checker. Add a new module here only after confirming it is effect-free;
    // if a module needs I/O, keep it out and have it call an adapter port.
    files: [
      "src/fleet-state.ts",
      "src/fleet-guard.ts",
      "src/loop-session.ts",
      "src/ui-model.ts",
      "src/ui-actions.ts",
      "src/tui-types.ts",
      "src/tui-format.ts",
      "src/tui-panel.ts",
      "src/tui-keys.ts",
      "src/tui-view.ts",
      "src/version-label.ts",
      "src/gui-controller.ts",
      "src/gui-board.ts",
      "src/tui-controller.ts",
    ],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            {
              group: ["node:*", "node:*/*"],
              message:
                "Pure core modules must not import Node I/O. Put the effect behind an adapter port.",
            },
            {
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
            },
          ],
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
    },
  },
)
