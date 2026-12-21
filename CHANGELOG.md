# Changelog

What changed in this SDK, newest first.

## Unreleased

### 2026-12-21 (API description f3728c1a3cb5)

**Breaking changes**

- A required decimal property refuses null: Setting a required decimal property of a request to null now throws an ArgumentNullException instead of storing null. Optional decimal properties still accept null.

**Fixed**

- The READMEs match the code: The README of each SDK is corrected where it described something the code no longer does: supported versions, error classes, streaming helpers and links to the documentation.

