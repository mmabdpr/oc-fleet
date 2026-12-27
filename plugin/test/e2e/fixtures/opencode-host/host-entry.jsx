/**
 * @typedef {object} HostExportSource
 * @property {string} module Module specifier resolved by the build script.
 * @property {string} imported Export name exposed by that module.
 */

/**
 * Export table for the pinned OpenCode TUI host package. The build resolves
 * each module specifier against the pinned upstream checkout and emits
 * ordinary re-exports, so this checked-in input has no unresolved aliases.
 * @type {Readonly<Record<string, HostExportSource>>}
 */
export const hostExports = {
    PluginContextProvider: { module: "@opencode/plugin/tui", imported: "PluginContextProvider" },
    ClipboardProvider: { module: "@opencode-tui/context/clipboard", imported: "ClipboardProvider" },
    ConfigProvider: { module: "@opencode-tui/config/index", imported: "ConfigProvider" },
    resolveConfig: { module: "@opencode-tui/config/index", imported: "resolve" },
    Keymap: { module: "@opencode-tui/context/keymap", imported: "Keymap" },
    InteractivityProvider: { module: "@opencode-tui/context/interactivity", imported: "InteractivityProvider" },
    ThemeProvider: { module: "@opencode-tui/context/theme", imported: "ThemeProvider" },
    useThemes: { module: "@opencode-tui/context/theme", imported: "useThemes" },
    useTheme: { module: "@opencode-tui/context/theme", imported: "useTheme" },
    DialogProvider: { module: "@opencode-tui/ui/dialog", imported: "DialogProvider" },
    useDialog: { module: "@opencode-tui/ui/dialog", imported: "useDialog" },
    Dialog: { module: "@opencode-tui/ui/dialog", imported: "Dialog" },
    ToastProvider: { module: "@opencode-tui/ui/toast", imported: "ToastProvider" },
    useToast: { module: "@opencode-tui/ui/toast", imported: "useToast" },
    createPluginContext: { module: "@opencode-tui/plugin/api", imported: "createPluginContext" },
    createDialogApi: { module: "@opencode-tui/plugin/api", imported: "createDialogApi" },
    PluginBoundary: { module: "@opencode-tui/plugin/api", imported: "PluginBoundary" },
    PluginSlotProvider: { module: "opencode-host/slot-provider", imported: "PluginSlotProvider" },
    resolveSlots: { module: "@opencode-tui/plugin/structure", imported: "resolveSlots" },
    Slot: { module: "@opencode-tui/plugin/render", imported: "Slot" },
    PanelProvider: { module: "@opencode-tui/context/panel", imported: "PanelProvider" },
    usePanel: { module: "@opencode-tui/context/panel", imported: "usePanel" },
    createPanelState: { module: "@opencode-tui/context/panel", imported: "createPanelState" },
    PanelHost: { module: "@opencode-tui/component/panel-host", imported: "PanelHost" },
}
