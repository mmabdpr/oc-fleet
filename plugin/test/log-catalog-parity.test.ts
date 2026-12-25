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
