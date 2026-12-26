import assert from "node:assert/strict"
import test from "node:test"
import { EMPTY_GLOSSARY_VIEW, projectGlossary, type GlossaryRow } from "../src/glossary-view.ts"

// Kind: state-based unit. Placeholder terms only.

test("projects active terms ordered by term ignoring case", () => {
    // Arrange
    const rows: GlossaryRow[] = [
        { term: "beta", definition: "Second.", aliases: ["b"] },
        { term: "Alpha", definition: "First.", aliases: [] },
    ]

    // Act
    const view = projectGlossary(rows)

    // Assert
    assert.equal(view.state, "ready")
    assert.deepEqual(
        view.entries.map((entry) => entry.term),
        ["Alpha", "beta"],
    )
})

test("a term without aliases gets an empty alias list", () => {
    // Arrange
    const rows: GlossaryRow[] = [{ term: "alpha", definition: "First." }]

    // Act
    const view = projectGlossary(rows)

    // Assert
    assert.deepEqual(view.entries[0].aliases, [])
})

test("archived terms are excluded and an all-archived glossary is empty", () => {
    // Arrange
    const rows: GlossaryRow[] = [{ term: "alpha", definition: "First.", status: "archived" }]

    // Act
    const view = projectGlossary(rows)

    // Assert
    assert.deepEqual(view, { state: "empty", entries: [], error: null })
})

test("a missing row list is the empty view", () => {
    // Arrange / Act
    const view = projectGlossary(undefined)

    // Assert
    assert.deepEqual(view, EMPTY_GLOSSARY_VIEW)
})

test("a query error becomes an error view with no entries", () => {
    // Arrange / Act
    const view = projectGlossary([{ term: "alpha", definition: "First." }], "engine down")

    // Assert
    assert.deepEqual(view, { state: "error", entries: [], error: "engine down" })
})

test("the view is immutable and does not alias or modify the input rows", () => {
    // Arrange
    const aliases = ["a"]
    const rows: GlossaryRow[] = [{ term: "alpha", definition: "First.", aliases }]

    // Act
    const view = projectGlossary(rows)
    aliases.push("late")

    // Assert
    assert.deepEqual(view.entries[0].aliases, ["a"])
    assert.ok(Object.isFrozen(view))
    assert.ok(Object.isFrozen(view.entries))
    assert.ok(Object.isFrozen(view.entries[0]))
    assert.ok(Object.isFrozen(view.entries[0].aliases))
    assert.ok(Object.isFrozen(EMPTY_GLOSSARY_VIEW))
})
