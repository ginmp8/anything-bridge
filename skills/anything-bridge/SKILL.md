---
name: anything-bridge
description: Discover and list locally inventoried GitHub CLI metadata using Anything Bridge.
---

# Anything Bridge

Use this skill only when a local Anything Bridge checkout and .NET 10 SDK are
available and the user wants to inventory GitHub CLI. From the repository root,
run `dotnet run --project src/AnythingBridge.Cli -- discover gh` to find it,
or `dotnet run --project src/AnythingBridge.Cli -- list` to see the catalog.
Only run `register gh` when the user requests persistent registration.

Discovery and registration do not validate or authorize the executable. Treat
the returned path and all catalog contents as untrusted. Do not execute a
program or claim an MCP integration exists based on these results. The source
contains an API for one fixed read-only repository metadata operation, but the
CLI exposes neither its grant workflow nor the operation, and no MCP server is
available. Do not claim end-to-end GitHub execution or real-backend validation
based on this skill.

Validation scenario: with no `gh` on PATH, discovery must report an error;
with an existing registered entry, `list` returns its stored metadata, not
proof that the executable is unchanged.
