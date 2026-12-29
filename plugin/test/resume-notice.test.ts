import assert from "node:assert/strict"
import test from "node:test"
import { resumeNotice } from "../src/resume-notice.ts"

const RESUMED = "Auto ticks resumed."

// Test kind: state-based unit test of the resume outcome wording.
test("resume notice announces a resume when nothing is paused", () => {
    // Arrange
    const result = { paused: false }

    // Act
    const notice = resumeNotice(result, RESUMED)

    // Assert
    assert.deepEqual(notice, { message: RESUMED, variant: "success" })
})

test("resume notice treats a missing result as resumed", () => {
    // Arrange
    const result = null

    // Act
    const notice = resumeNotice(result, RESUMED)

    // Assert
    assert.deepEqual(notice, { message: RESUMED, variant: "success" })
})

test("resume notice keeps the effective pause reason", () => {
    // Arrange
    const result = { paused: true, paused_reason: "  peak hours (01:00-04:00 UTC)  " }

    // Act
    const notice = resumeNotice(result, RESUMED)

    // Assert
    assert.deepEqual(notice, {
        message: "Manual pause cleared. Auto-ticks remain paused: peak hours (01:00-04:00 UTC)",
        variant: "warning",
    })
})

test("resume notice stays honest without a reason", () => {
    // Arrange
    const result = { paused: true, paused_reason: 7 }

    // Act
    const notice = resumeNotice(result, RESUMED)

    // Assert
    assert.deepEqual(notice, { message: "Manual pause cleared. Auto-ticks remain paused.", variant: "warning" })
})

test("resume notice hides internal pause details", () => {
    // Arrange
    const result = { paused: true, paused_reason: "session ses_abc123 at /Users/dev/project" }

    // Act
    const notice = resumeNotice(result, RESUMED)

    // Assert
    assert.deepEqual(notice, { message: "Manual pause cleared. Auto-ticks remain paused.", variant: "warning" })
})
