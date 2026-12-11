import { readFileSync } from "node:fs"

type PackageMetadata = {
    version?: unknown
}

const packageUrl = new URL("../package.json", import.meta.url)

/** Read and validate a package manifest version, failing loudly when it is missing. */
export function pluginVersion(metadata: PackageMetadata, source: URL): string {
    if (typeof metadata.version !== "string" || metadata.version.trim().length === 0) {
        throw new Error(`oc-fleet package metadata is missing a version: ${source.pathname}`)
    }
    return metadata.version
}

const metadata = JSON.parse(readFileSync(packageUrl, "utf8")) as PackageMetadata

/** The version displayed by the plugin, sourced from the package manifest. */
export const PLUGIN_VERSION = pluginVersion(metadata, packageUrl)

/** Attach the plugin version to a structured RPC/status payload. */
export function withPluginVersion<T extends object>(value: T): T & { plugin_version: string } {
    return { ...value, plugin_version: PLUGIN_VERSION }
}
