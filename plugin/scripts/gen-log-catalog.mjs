import { readFile, writeFile } from "node:fs/promises"
import { dirname, resolve } from "node:path"
import { fileURLToPath, pathToFileURL } from "node:url"
import prettier from "prettier"

const scriptDir = dirname(fileURLToPath(import.meta.url))
const defaultCatalogPath = resolve(scriptDir, "../../spec/logging/catalog.v1.json")
const defaultOutputPath = resolve(scriptDir, "../src/log-catalog.generated.ts")

function fieldValues(catalog, code, fieldName, property) {
    const event = catalog.events.find((candidate) => candidate.code === code)
    const field = event?.fields.find((candidate) => candidate.name === fieldName)
    const values = field?.[property]
    if (!Array.isArray(values)) throw new Error(`catalog is missing ${code}.${fieldName}.${property}`)
    return values
}

const TOKEN_PATTERN = "^[a-z0-9][a-z0-9_.:-]*$"
const TOKEN_MAX_LENGTH = 64

function attrPropertiesFromCatalog(catalog) {
    const byName = new Map()
    for (const event of catalog.events) {
        for (const field of event.fields) {
            if (field.name === "origin") continue
            let kinds = byName.get(field.name)
            if (!kinds) {
                kinds = new Map()
                byName.set(field.name, kinds)
            }
            const existing = kinds.get(field.kind)
            const allowedValues = new Set(existing?.allowedValues ?? [])
            for (const value of field.allowed_values ?? []) allowedValues.add(value)
            const minimum =
                field.minimum === undefined
                    ? existing?.minimum
                    : existing?.minimum === undefined
                      ? field.minimum
                      : Math.min(existing.minimum, field.minimum)
            const maximum =
                field.maximum === undefined
                    ? existing?.maximum
                    : existing?.maximum === undefined
                      ? field.maximum
                      : Math.max(existing.maximum, field.maximum)
            kinds.set(field.kind, {
                kind: field.kind,
                allowedValues,
                minimum,
                maximum,
                allHaveMaximum: (existing?.allHaveMaximum ?? true) && field.maximum !== undefined,
                maxLength: Math.max(existing?.maxLength ?? 0, field.max_length ?? TOKEN_MAX_LENGTH),
            })
        }
    }
    const properties = {}
    for (const [name, kinds] of byName) {
        const schemas = [...kinds.values()].map((variant) => {
            if (variant.kind === "number") {
                return {
                    type: "integer",
                    ...(variant.minimum === undefined ? {} : { minimum: variant.minimum }),
                    ...(variant.allHaveMaximum && variant.maximum !== undefined ? { maximum: variant.maximum } : {}),
                }
            }
            if (variant.kind === "boolean") return { type: "boolean" }
            if (variant.kind === "text") return { type: "string", enum: [...variant.allowedValues] }
            return { type: "string", pattern: TOKEN_PATTERN, maxLength: variant.maxLength }
        })
        properties[name] = schemas.length === 1 ? schemas[0] : { anyOf: schemas }
    }
    return properties
}

export function validateAliases(catalog) {
    const byCode = new Map(catalog.events.map((event) => [event.code, event]))
    for (const event of catalog.events) {
        if (event.alias_of === undefined) continue
        if (typeof event.alias_of !== "string" || event.alias_of.length === 0) {
            throw new Error(`catalog event ${event.code} has a malformed alias_of`)
        }
        if (event.alias_of === event.code) throw new Error(`catalog event ${event.code} aliases itself`)
        const target = byCode.get(event.alias_of)
        if (!target) throw new Error(`catalog event ${event.code} aliases unknown event ${event.alias_of}`)
        if (target.alias_of !== undefined) {
            throw new Error(`catalog event ${event.code} aliases ${target.code}, which is itself an alias`)
        }
    }
}

function buildCatalogModel(catalog) {
    validateAliases(catalog)
    const levels = fieldValues(catalog, "logging.pipeline.dropped", "level", "allowed_values")
    const outcomes = [...new Set(catalog.events.flatMap((event) => event.outcomes ?? []))]
    if (outcomes.length === 0) throw new Error("catalog is missing outcomes")
    const origins = fieldValues(catalog, "plugin.rpc.call", "origin", "allowed_values")
    const dropReasons = fieldValues(catalog, "logging.ingress.dropped", "reason", "allowed_values")
    const events = catalog.events.map((event) => ({
        code: event.code,
        ...(event.alias_of === undefined ? {} : { aliasOf: event.alias_of }),
        defaultLevel: event.default_level,
        subsystem: event.subsystem,
        allowedErrors: event.allowed_errors ?? [],
        outcomes: event.outcomes ?? [],
        fields: event.fields.map((field) => ({
            name: field.name,
            kind: field.kind,
            ...(field.allowed_values === undefined ? {} : { allowedValues: field.allowed_values }),
            ...(field.minimum === undefined ? {} : { minimum: field.minimum }),
            ...(field.maximum === undefined ? {} : { maximum: field.maximum }),
            ...(field.max_length === undefined ? {} : { maxLength: field.max_length }),
        })),
    }))
    return {
        schemaVersion: catalog.schema_version,
        events,
        levels,
        outcomes,
        origins,
        dropReasons,
        attrProperties: attrPropertiesFromCatalog(catalog),
    }
}

function literal(value) {
    return JSON.stringify(value, null, 2)
}

function sourceFromModel(model) {
    const codes = model.events.map((event) => event.code)
    const eventsObject = model.events
        .map((event) => `  ${JSON.stringify(event.code)}: ${literal(event).replace(/\n/g, "\n  ")},`)
        .join("\n")

    return `// Generated from spec/logging/catalog.v1.json by plugin/scripts/gen-log-catalog.mjs.
// Do not edit by hand; run \`node scripts/gen-log-catalog.mjs\` in plugin/ to refresh.

export const LOG_CATALOG_SCHEMA_VERSION = ${literal(model.schemaVersion)} as const

export const LOG_EVENT_CODES = ${literal(codes)} as const

export type LogEventCode = (typeof LOG_EVENT_CODES)[number]

export const LOG_LEVELS = ${literal(model.levels)} as const

export type LogLevel = (typeof LOG_LEVELS)[number]

export const LOG_OUTCOMES = ${literal(model.outcomes)} as const

export type LogOutcome = (typeof LOG_OUTCOMES)[number]

export const LOG_ORIGINS = ${literal(model.origins)} as const

export type LogOrigin = (typeof LOG_ORIGINS)[number]

export const LOG_INGRESS_DROP_REASONS = ${literal(model.dropReasons)} as const

export type LogIngressDropReason = (typeof LOG_INGRESS_DROP_REASONS)[number]

export type LogFieldKind = "number" | "boolean" | "text" | "token"

export interface LogFieldSchema {
  readonly name: string
  readonly kind: LogFieldKind
  readonly allowedValues?: readonly string[]
  readonly minimum?: number
  readonly maximum?: number
  readonly maxLength?: number
}

export interface LogEventSchema {
  readonly code: string
  readonly aliasOf?: string
  readonly defaultLevel: string
  readonly subsystem: string
  readonly allowedErrors: readonly string[]
  readonly outcomes: readonly string[]
  readonly fields: readonly LogFieldSchema[]
}

export const LOG_EVENTS: Readonly<Record<LogEventCode, LogEventSchema>> = {
${eventsObject}
}

export const LOG_ATTR_PROPERTIES: Readonly<Record<string, Record<string, unknown>>> = ${literal(model.attrProperties)}
`
}

export async function renderLogCatalog(catalog, outputPath = defaultOutputPath) {
    const config = await prettier.resolveConfig(outputPath, { editorconfig: true })
    return prettier.format(sourceFromModel(buildCatalogModel(catalog)), {
        ...config,
        parser: "typescript",
    })
}

export async function generateLogCatalog(catalogPath = defaultCatalogPath, outputPath = defaultOutputPath) {
    const catalog = JSON.parse(await readFile(catalogPath, "utf8"))
    const source = await renderLogCatalog(catalog, outputPath)
    await writeFile(outputPath, source)
    return source
}

const invokedPath = process.argv[1] ? pathToFileURL(resolve(process.argv[1])).href : ""
if (import.meta.url === invokedPath) {
    await generateLogCatalog()
}
