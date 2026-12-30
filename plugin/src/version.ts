import type { PluginFilesystem } from "./ports.ts"

interface PackageMetadata {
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

/** Read and validate the plugin package manifest through the filesystem port. */
export function loadPluginVersion(filesystem: PluginFilesystem, source: URL = packageUrl): string {
    const metadata = JSON.parse(filesystem.read(source)) as PackageMetadata
    return pluginVersion(metadata, source)
}

/** Attach the plugin version to a structured RPC/status payload. */
export function withPluginVersion<T extends object>(value: T, version: string): T & { plugin_version: string } {
    return { ...value, plugin_version: version }
}
