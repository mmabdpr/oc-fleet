import { readFileSync } from "node:fs"

type PackageMetadata = {
    version?: unknown
}

const packageUrl = new URL("../package.json", import.meta.url)
const metadata = JSON.parse(readFileSync(packageUrl, "utf8")) as PackageMetadata
if (typeof metadata.version !== "string" || metadata.version.trim().length === 0) {
    throw new Error(`oc-fleet package metadata is missing a version: ${packageUrl.pathname}`)
}

/** The version displayed by the plugin, sourced from the package manifest. */
export const PLUGIN_VERSION = metadata.version

/** Attach the plugin version to a structured RPC/status payload. */
export function withPluginVersion<T extends object>(value: T): T & { plugin_version: string } {
    return { ...value, plugin_version: PLUGIN_VERSION }
}
