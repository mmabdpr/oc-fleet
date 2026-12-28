// Contract tests (R-0003): the generated TypeScript catalog and renderer output
// must match the shared JSON catalog exactly and remain deterministic.
import assert from "node:assert/strict"
import { readFile } from "node:fs/promises"
import test from "node:test"
import { fileURLToPath } from "node:url"
import {
    LOG_ATTR_PROPERTIES,
    LOG_CATALOG_SCHEMA_VERSION,
    LOG_EVENT_CODES,
    LOG_EVENTS,
    LOG_INGRESS_DROP_REASONS,
    LOG_LEVELS,
    LOG_ORIGINS,
    LOG_OUTCOMES,
} from "../src/log-catalog.generated.ts"

// Boundary kind (R-0003): contract test between the shared logging catalog JSON
// and the generated TypeScript module the plugin compiles against.

type CatalogField = {
    name: string
    kind: string
    allowed_values?: string[]
    minimum?: number
    maximum?: number
    max_length?: number
}

type CatalogEvent = {
    code: string
    alias_of?: string
    default_level: string
    subsystem: string
    allowed_errors?: string[]
    outcomes?: string[]
    fields: CatalogField[]
}

type Catalog = {
    schema_version: number
    events: CatalogEvent[]
}

const catalog = JSON.parse(
    await readFile(fileURLToPath(new URL("../../spec/logging/catalog.v1.json", import.meta.url)), "utf8"),
) as Catalog

test("generated catalog constants match the shared logging catalog", () => {
    // Arrange
    const expectedEvents = catalog.events.map((event) => event.code)
    const expectedOutcomes = [...new Set(catalog.events.flatMap((event) => event.outcomes ?? []))]
    const runtimeOutcomes = catalog.events.find((event) => event.outcomes?.length)?.outcomes ?? []
    const originEvent = catalog.events.find((event) => event.code === "plugin.rpc.call")
    const dropEvent = catalog.events.find((event) => event.code === "logging.ingress.dropped")
    const levelEvent = catalog.events.find((event) => event.code === "logging.pipeline.dropped")
    const expectedLevels = levelEvent?.fields.find((field) => field.name === "level")?.allowed_values ?? []
    const expectedOrigins = originEvent?.fields.find((field) => field.name === "origin")?.allowed_values ?? []
    const expectedDropReasons = dropEvent?.fields.find((field) => field.name === "reason")?.allowed_values ?? []

    // Act
    const actualEvents = [...LOG_EVENT_CODES]
    const actualLevels = [...LOG_LEVELS]
    const actualOrigins = [...LOG_ORIGINS]
    const actualDropReasons = [...LOG_INGRESS_DROP_REASONS]
    const actualOutcomes = [...LOG_OUTCOMES]

    // Assert
    assert.equal(LOG_CATALOG_SCHEMA_VERSION, catalog.schema_version)
    assert.deepEqual(actualEvents, expectedEvents)
    assert.deepEqual(actualLevels, expectedLevels)
    assert.deepEqual(actualOrigins, expectedOrigins)
    assert.deepEqual(actualDropReasons, expectedDropReasons)
    assert.deepEqual(actualOutcomes, runtimeOutcomes)
    assert.deepEqual([...expectedOutcomes].sort(), [...actualOutcomes].sort())
})

test("every generated event mirrors its catalog schema and closed fields", () => {
    // Arrange
    const expected = catalog.events

    // Act
    const actual = Object.values(LOG_EVENTS)

    // Assert
    assert.equal(actual.length, expected.length)
    for (const event of expected) {
        const generated = LOG_EVENTS[event.code as keyof typeof LOG_EVENTS]
        assert.ok(generated, `missing generated event ${event.code}`)
        assert.equal(generated.code, event.code)
        assert.equal(generated.aliasOf, event.alias_of)
        assert.equal(generated.defaultLevel, event.default_level)
        assert.equal(generated.subsystem, event.subsystem)
        assert.deepEqual([...generated.allowedErrors], event.allowed_errors ?? [])
        assert.deepEqual([...generated.outcomes], event.outcomes ?? [])
        assert.deepEqual(
            generated.fields.map((field) => ({
                name: field.name,
                kind: field.kind,
                ...(field.allowedValues === undefined ? {} : { allowed_values: [...field.allowedValues] }),
                ...(field.minimum === undefined ? {} : { minimum: field.minimum }),
                ...(field.maximum === undefined ? {} : { maximum: field.maximum }),
                ...(field.maxLength === undefined ? {} : { max_length: field.maxLength }),
            })),
            event.fields,
        )
    }
})

test("closed attribute schemas combine catalog variants and never accept origin", () => {
    // Arrange
    const expectedNames = [
        ...new Set(catalog.events.flatMap((event) => event.fields.map((field) => field.name))),
    ].filter((name) => name !== "origin")
    const dropEvent = catalog.events.find((event) => event.code === "logging.ingress.dropped")
    const dropReasons = dropEvent?.fields.find((field) => field.name === "reason")?.allowed_values ?? []

    // Act
    const properties = LOG_ATTR_PROPERTIES
    const reasonProperty = properties.reason as { anyOf?: Array<{ enum?: string[] }>; enum?: string[] }
    const reasonValues = reasonProperty?.anyOf?.flatMap((variant) => variant.enum ?? []) ?? reasonProperty?.enum ?? []

    // Assert
    assert.deepEqual(Object.keys(properties).sort(), expectedNames.sort())
    assert.equal(Object.hasOwn(properties, "origin"), false)
    for (const reason of dropReasons) assert.ok(reasonValues.includes(reason))
    for (const schema of Object.values(properties)) {
        assert.equal(schema.additionalProperties, undefined)
        assert.equal(schema.type === "object", false)
    }
})

test("the generator reproduces the committed generated module and is idempotent", async () => {
    // Arrange
    const scriptUrl = new URL("../scripts/gen-log-catalog.mjs", import.meta.url).href
    const generator = (await import(scriptUrl)) as {
        renderLogCatalog(catalog: unknown, outputPath?: string): Promise<string>
    }
    const generatedPath = fileURLToPath(new URL("../src/log-catalog.generated.ts", import.meta.url))
    const committed = await readFile(generatedPath, "utf8")

    // Act
    const first = await generator.renderLogCatalog(catalog, generatedPath)
    const second = await generator.renderLogCatalog(catalog, generatedPath)

    // Assert
    assert.equal(first, committed)
    assert.equal(second, committed)
})

test("catalog aliases point at existing canonical events and keep legacy schemas", () => {
    // Arrange
    const aliases = Object.values(LOG_EVENTS).filter((event) => event.aliasOf !== undefined)

    // Act
    const pairs = aliases.map((event) => [event.code, event.aliasOf]).sort()
    const targets = aliases.map((event) => LOG_EVENTS[event.aliasOf as keyof typeof LOG_EVENTS])

    // Assert
    assert.deepEqual(pairs, [
        ["engine.user.action", "ui.action.invoke"],
        ["logging.probe", "logging.write_probe"],
    ])
    for (const target of targets) {
        assert.ok(target)
        assert.equal(target.aliasOf, undefined)
    }
    assert.deepEqual(
        LOG_EVENTS["engine.user.action"].fields.map((field) => field.name),
        ["method"],
    )
})

test("the generator rejects malformed, unknown, self, and chained aliases", async () => {
    // Arrange
    const scriptUrl = new URL("../scripts/gen-log-catalog.mjs", import.meta.url).href
    const generator = (await import(scriptUrl)) as { validateAliases(catalog: unknown): void }
    const base = (extra: Record<string, unknown>[]) => ({
        events: [{ code: "a.base", fields: [] }, ...extra.map((e) => ({ fields: [], ...e }))],
    })
    const cases: Array<[string, unknown, RegExp]> = [
        ["malformed", base([{ code: "a.x", alias_of: "" }]), /malformed/],
        ["non-string", base([{ code: "a.x", alias_of: 3 }]), /malformed/],
        ["self", base([{ code: "a.x", alias_of: "a.x" }]), /itself\b/],
        ["unknown", base([{ code: "a.x", alias_of: "a.missing" }]), /unknown/],
        [
            "chained",
            base([
                { code: "a.x", alias_of: "a.y" },
                { code: "a.y", alias_of: "a.base" },
            ]),
            /itself an alias/,
        ],
    ]

    // Act
    const results = cases.map(([, catalogCase]) => {
        try {
            generator.validateAliases(catalogCase)
            return ""
        } catch (error) {
            return (error as Error).message
        }
    })

    // Assert
    cases.forEach(([name, , pattern], index) => assert.match(results[index], pattern, name))
    assert.doesNotThrow(() => generator.validateAliases(base([{ code: "a.x", alias_of: "a.base" }])))
})

function fieldNamed(target: Catalog, code: string, name: string): CatalogField {
    const event = target.events.find((candidate) => candidate.code === code)
    const field = event?.fields.find((candidate) => candidate.name === name)
    if (!field) throw new Error(`fixture is missing ${code}.${name}`)
    return field
}

async function loadRenderGenerator() {
    const scriptUrl = new URL("../scripts/gen-log-catalog.mjs", import.meta.url).href
    return (await import(scriptUrl)) as {
        renderLogCatalog(catalog: unknown, outputPath?: string): Promise<string>
    }
}

test("the generator rejects a catalog missing a required event", async () => {
    // Arrange
    const generator = await loadRenderGenerator()
    const withoutOriginEvent = {
        ...catalog,
        events: catalog.events.filter((event) => event.code !== "plugin.rpc.call"),
    }

    // Act
    const rendering = generator.renderLogCatalog(withoutOriginEvent)

    // Assert
    await assert.rejects(rendering, /catalog is missing plugin\.rpc\.call\.origin\.allowed_values/)
})

test("the generator rejects a catalog missing a required field", async () => {
    // Arrange
    const generator = await loadRenderGenerator()
    const withoutReasonField = {
        ...catalog,
        events: catalog.events.map((event) =>
            event.code === "logging.ingress.dropped" ? { ...event, fields: [] } : event,
        ),
    }

    // Act
    const rendering = generator.renderLogCatalog(withoutReasonField)

    // Assert
    await assert.rejects(rendering, /catalog is missing logging\.ingress\.dropped\.reason\.allowed_values/)
})

test("the generator rejects a catalog missing a field value list", async () => {
    // Arrange
    const generator = await loadRenderGenerator()
    const withoutLevelValues = structuredClone(catalog)
    delete fieldNamed(withoutLevelValues, "logging.pipeline.dropped", "level").allowed_values

    // Act
    const rendering = generator.renderLogCatalog(withoutLevelValues)

    // Assert
    await assert.rejects(rendering, /catalog is missing logging\.pipeline\.dropped\.level\.allowed_values/)
})

test("the generator rejects a catalog with no outcomes", async () => {
    // Arrange
    const generator = await loadRenderGenerator()
    const withoutOutcomes = {
        ...catalog,
        events: catalog.events.map((event) => {
            const clone = { ...event }
            delete clone.outcomes
            return clone
        }),
    }

    // Act
    const rendering = generator.renderLogCatalog(withoutOutcomes)

    // Assert
    await assert.rejects(rendering, /catalog is missing outcomes/)
})

test("closed attribute schemas cover numeric bounds, booleans, text merges, token limits, and mixed kinds", async () => {
    // Arrange
    const generator = await loadRenderGenerator()
    const schemaCatalog = {
        schema_version: 1,
        events: [
            {
                code: "logging.pipeline.dropped",
                default_level: "info",
                subsystem: "logging",
                outcomes: ["recorded"],
                fields: [
                    { name: "level", kind: "text", allowed_values: ["info", "warn"] },
                    { name: "bounded", kind: "number", minimum: 2, maximum: 8 },
                    { name: "unbounded", kind: "number", minimum: 1 },
                    { name: "flag", kind: "boolean" },
                    { name: "mode", kind: "text", allowed_values: ["fast"] },
                    { name: "tag", kind: "token", max_length: 16 },
                    { name: "plainTag", kind: "token" },
                    { name: "mixed", kind: "text", allowed_values: ["a"] },
                ],
            },
            {
                code: "plugin.rpc.call",
                default_level: "info",
                subsystem: "plugin",
                fields: [
                    { name: "origin", kind: "token", allowed_values: ["ui", "cli"] },
                    { name: "bounded", kind: "number", minimum: 4, maximum: 6 },
                    { name: "mode", kind: "text", allowed_values: ["slow", "fast"] },
                    { name: "tag", kind: "token", max_length: 32 },
                    { name: "mixed", kind: "boolean" },
                ],
            },
            {
                code: "logging.ingress.dropped",
                default_level: "warn",
                subsystem: "logging",
                fields: [{ name: "reason", kind: "text", allowed_values: ["overflow"] }],
            },
        ],
    }

    // Act
    const source = await generator.renderLogCatalog(schemaCatalog)

    // Assert
    assert.match(source, /bounded: \{\s+type: "integer",\s+minimum: 2,\s+maximum: 8,\s+\}/)
    assert.match(source, /unbounded: \{\s+type: "integer",\s+minimum: 1,\s+\}/)
    assert.match(source, /flag: \{\s+type: "boolean",\s+\}/)
    assert.match(source, /mode: \{\s+type: "string",\s+enum: \["fast", "slow"\],\s+\}/)
    assert.match(
        source,
        /tag: \{\s+type: "string",\s+pattern: "\^\[a-z0-9\]\[a-z0-9_\.:-\]\*\$",\s+maxLength: 32,\s+\}/,
    )
    assert.match(
        source,
        /plainTag: \{\s+type: "string",\s+pattern: "\^\[a-z0-9\]\[a-z0-9_\.:-\]\*\$",\s+maxLength: 64,\s+\}/,
    )
    assert.match(
        source,
        /mixed: \{\s+anyOf: \[\s+\{\s+type: "string",\s+enum: \["a"\],\s+\},\s+\{\s+type: "boolean",\s+\},\s+\],\s+\}/,
    )
    assert.doesNotMatch(source, /origin:/)
})
