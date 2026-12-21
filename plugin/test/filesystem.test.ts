import { defineFilesystemContracts } from "./contracts/filesystem.ts"

// Boundary kind (R-0003): contract tests for the PluginFilesystem port. The
// suite runs the same semantic cases against the real Node adapter and the
// in-memory fake, plus the crash doubles for missing, colliding, and
// permission-denied operations.
defineFilesystemContracts()
