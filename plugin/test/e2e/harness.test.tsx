import { describe, expect, it } from "vitest"
import { mousePressSequence, mouseReleaseSequence, namedKeySequence } from "./harness/input.ts"
import { findTextInLines } from "./harness/screen.ts"

describe("terminal input encoding (state-based unit tests)", () => {
    it("encodes a mouse press with the SGR M terminator", () => {
        // Arrange
        const column = 7
        const row = 3

        // Act
        const encoded = mousePressSequence(column, row)

        // Assert
        expect(encoded).toBe("\x1b[<0;7;3M")
    })

    it("encodes a mouse release with the SGR m terminator", () => {
        // Arrange
        const column = 7
        const row = 3

        // Act
        const encoded = mouseReleaseSequence(column, row)

        // Assert
        expect(encoded).toBe("\x1b[<0;7;3m")
    })

    it("encodes named keys as terminal escape sequences", () => {
        // Arrange
        const expected: Record<"up" | "down" | "left" | "right" | "enter" | "escape", string> = {
            up: "\x1b[A",
            down: "\x1b[B",
            left: "\x1b[D",
            right: "\x1b[C",
            enter: "\r",
            escape: "\x1b",
        }

        // Act
        const encoded = Object.fromEntries(
            Object.keys(expected).map((key) => [key, namedKeySequence(key as keyof typeof expected)]),
        )

        // Assert
        expect(encoded).toEqual(expected)
    })

    it("rejects a mouse coordinate outside the terminal cell grid", () => {
        // Arrange
        const invalid = 0

        // Act
        const encode = () => mousePressSequence(invalid, 1)

        // Assert
        expect(encode).toThrow(RangeError)
    })
})

describe("terminal screen text lookup (state-based unit tests)", () => {
    it("finds the requested occurrence with 1-based cell coordinates", () => {
        // Arrange
        const lines = ["first row", "second row with Changed", "third row with Changed"]

        // Act
        const point = findTextInLines(lines, "Changed", 1)

        // Assert
        expect(point).toEqual({ column: 16, row: 3 })
    })

    it("returns undefined when the text is not on screen", () => {
        // Arrange
        const lines = ["nothing here"]

        // Act
        const point = findTextInLines(lines, "Changed")

        // Assert
        expect(point).toBeUndefined()
    })

    it("rejects an empty search string", () => {
        // Arrange
        const lines = ["row"]

        // Act
        const find = () => findTextInLines(lines, "")

        // Assert
        expect(find).toThrow(RangeError)
    })

    it("rejects a negative occurrence", () => {
        // Arrange
        const lines = ["row"]

        // Act
        const find = () => findTextInLines(lines, "row", -1)

        // Assert
        expect(find).toThrow(RangeError)
    })
})
