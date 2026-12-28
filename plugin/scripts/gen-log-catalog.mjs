import { readFile, writeFile } from "node:fs/promises"
import { dirname, resolve } from "node:path"
import { fileURLToPath, pathToFileURL } from "node:url"
import prettier from "prettier"

const scriptDir = dirname(fileURLToPath(import.meta.url))
const defaultCatalogPath = resolve(scriptDir, "../../spec/logging/catalog.v1.json")
const defaultOutputPath = resolve(scriptDir, "../src/log-catalog.generated.ts")

/**
 * @typedef {object} RawCatalogField
 * @property {string} name
 * @property {string} kind
 * @property {string[]} [allowed_values]
 * @property {number} [minimum]
 * @property {number} [maximum]
 * @property {number} [max_length]
 */

/**
 * @typedef {object} RawCatalogEvent
 * @property {string} code
 * @property {string} [alias_of]
 * @property {string} default_level
 * @property {string} subsystem
 * @property {string[]} [allowed_errors]
 * @property {string[]} [outcomes]
 * @property {RawCatalogField[]} fields
 */

/**
 * @typedef {object} RawCatalog
 * @property {number} schema_version
 * @property {RawCatalogEvent[]} events
 */

/**
 * @typedef {object} CatalogFieldModel
 * @property {string} name
 * @property {string} kind
 * @property {string[]} [allowedValues]
 * @property {number} [minimum]
 * @property {number} [maximum]
 * @property {number} [maxLength]
 */

/**
 * @typedef {object} CatalogEventModel
 * @property {string} code
 * @property {string} [aliasOf]
 * @property {string} defaultLevel
 * @property {string} subsystem
 * @property {string[]} allowedErrors
 * @property {string[]} outcomes
 * @property {CatalogFieldModel[]} fields
 */

/**
 * @typedef {object} CatalogModel
 * @property {number} schemaVersion
 * @property {CatalogEventModel[]} events
 * @property {string[]} levels
 * @property {string[]} outcomes
 * @property {string[]} origins
 * @property {string[]} dropReasons
 * @property {Record<string, unknown>} attrProperties
 */

/**
 * @typedef {object} AttrVariant
 * @property {string} kind
 * @property {Set<string>} allowedValues
 * @property {number | undefined} minimum
 * @property {number | undefined} maximum
 * @property {boolean} allHaveMaximum
 * @property {number} maxLength
 */

/**
 * @param {unknown} value
 * @returns {value is string}
 */
function isNonEmptyString(value) {
    return typeof value === "string" && value.length > 0
}

/**
 * @param {RawCatalog} catalog
 * @param {string} code
 * @param {string} fieldName
 * @returns {string[]}
 */
function fieldValues(catalog, code, fieldName) {
    const event = catalog.events.find((candidate) => candidate.code === code)
    const field = event?.fields.find((candidate) => candidate.name === fieldName)
    const values = field?.allowed_values
    if (!Array.isArray(values)) throw new Error(`catalog is missing ${code}.${fieldName}.allowed_values`)
    return values
}

const TOKEN_PATTERN = "^[a-z0-9][a-z0-9_.:-]*$"
const TOKEN_MAX_LENGTH = 64

/**
 * @param {number | undefined} existing
 * @param {number | undefined} incoming
 * @returns {number | undefined}
 */
function mergeMinimum(existing, incoming) {
    if (incoming === undefined) return existing
    if (existing === undefined) return incoming
    return Math.min(existing, incoming)
}

/**
 * @param {number | undefined} existing
 * @param {number | undefined} incoming
 * @returns {number | undefined}
 */
function mergeMaximum(existing, incoming) {
    if (incoming === undefined) return existing
    if (existing === undefined) return incoming
    return Math.max(existing, incoming)
}

/**
 * @param {AttrVariant | undefined} existing
 * @param {RawCatalogField} field
 * @returns {AttrVariant}
 */
function mergeAttrVariant(existing, field) {
    const allowedValues = new Set(existing?.allowedValues ?? [])
    for (const value of field.allowed_values ?? []) allowedValues.add(value)
    return {
        kind: field.kind,
        allowedValues,
        minimum: mergeMinimum(existing?.minimum, field.minimum),
        maximum: mergeMaximum(existing?.maximum, field.maximum),
        allHaveMaximum: (existing?.allHaveMaximum ?? true) && field.maximum !== undefined,
        maxLength: Math.max(existing?.maxLength ?? 0, field.max_length ?? TOKEN_MAX_LENGTH),
    }
}

/**
 * @param {AttrVariant} variant
 * @returns {Record<string, unknown>}
 */
function schemaForVariant(variant) {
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
}

/**
 * @param {RawCatalog} catalog
 * @returns {Record<string, unknown>}
 */
function attrPropertiesFromCatalog(catalog) {
    /** @type {Map<string, Map<string, AttrVariant>>} */
    const byName = new Map()
    for (const event of catalog.events) {
        for (const field of event.fields) {
            if (field.name === "origin") continue
            let kinds = byName.get(field.name)
            if (!kinds) {
                kinds = new Map()
                byName.set(field.name, kinds)
            }
            kinds.set(field.kind, mergeAttrVariant(kinds.get(field.kind), field))
        }
    }
    /** @type {Record<string, unknown>} */
    const properties = {}
    for (const [name, kinds] of byName) {
        const schemas = [...kinds.values()].map(schemaForVariant)
        properties[name] = schemas.length === 1 ? schemas[0] : { anyOf: schemas }
    }
    return properties
}

/**
 * @param {RawCatalog} catalog
 * @returns {void}
 */
export function validateAliases(catalog) {
    /** @type {Map<string, RawCatalogEvent>} */
    const byCode = new Map()
    for (const event of catalog.events) byCode.set(event.code, event)
    for (const event of catalog.events) {
        if (event.alias_of === undefined) continue
        const aliasOf = event.alias_of
        if (!isNonEmptyString(aliasOf)) {
            throw new Error(`catalog event ${event.code} has a malformed alias_of`)
        }
        if (aliasOf === event.code) throw new Error(`catalog event ${event.code} aliases itself`)
        const target = byCode.get(aliasOf)
        if (!target) throw new Error(`catalog event ${event.code} aliases unknown event ${aliasOf}`)
        if (target.alias_of !== undefined) {
            throw new Error(`catalog event ${event.code} aliases ${target.code}, which is itself an alias`)
        }
    }
}

/**
 * @param {RawCatalogField} field
 * @returns {CatalogFieldModel}
 */
function modelField(field) {
    return {
        name: field.name,
        kind: field.kind,
        ...(field.allowed_values === undefined ? {} : { allowedValues: field.allowed_values }),
        ...(field.minimum === undefined ? {} : { minimum: field.minimum }),
        ...(field.maximum === undefined ? {} : { maximum: field.maximum }),
        ...(field.max_length === undefined ? {} : { maxLength: field.max_length }),
    }
}

/**
 * @param {RawCatalogEvent} event
 * @returns {CatalogEventModel}
 */
function modelEvent(event) {
    return {
        code: event.code,
        ...(event.alias_of === undefined ? {} : { aliasOf: event.alias_of }),
        defaultLevel: event.default_level,
        subsystem: event.subsystem,
        allowedErrors: event.allowed_errors ?? [],
        outcomes: event.outcomes ?? [],
        fields: event.fields.map(modelField),
    }
}

/**
 * @param {RawCatalog} catalog
 * @returns {CatalogModel}
 */
function buildCatalogModel(catalog) {
    validateAliases(catalog)
    const levels = fieldValues(catalog, "logging.pipeline.dropped", "level")
    const outcomes = [...new Set(catalog.events.flatMap((event) => event.outcomes ?? []))]
    if (outcomes.length === 0) throw new Error("catalog is missing outcomes")
    const origins = fieldValues(catalog, "plugin.rpc.call", "origin")
    const dropReasons = fieldValues(catalog, "logging.ingress.dropped", "reason")
    const events = catalog.events.map(modelEvent)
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

/**
 * @param {unknown} value
 * @returns {string}
 */
function literal(value) {
    return JSON.stringify(value, null, 2)
}

/**
 * @param {CatalogModel} model
 * @returns {string}
 */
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

/**
 * @param {RawCatalog} catalog
 * @param {string} [outputPath]
 * @returns {Promise<string>}
 */
export async function renderLogCatalog(catalog, outputPath = defaultOutputPath) {
    const config = await prettier.resolveConfig(outputPath, { editorconfig: true })
    return prettier.format(sourceFromModel(buildCatalogModel(catalog)), {
        ...config,
        parser: "typescript",
    })
}

/**
 * @param {unknown} value
 * @returns {RawCatalog}
 */
function asRawCatalog(value) {
    return /** @type {RawCatalog} */ (value)
}

/**
 * @param {string} [catalogPath]
 * @param {string} [outputPath]
 * @returns {Promise<string>}
 */
export async function generateLogCatalog(catalogPath = defaultCatalogPath, outputPath = defaultOutputPath) {
    const catalog = asRawCatalog(JSON.parse(await readFile(catalogPath, "utf8")))
    const source = await renderLogCatalog(catalog, outputPath)
    await writeFile(outputPath, source)
    return source
}

const invokedPath = process.argv[1] ? pathToFileURL(resolve(process.argv[1])).href : ""
if (import.meta.url === invokedPath) {
    await generateLogCatalog()
}
