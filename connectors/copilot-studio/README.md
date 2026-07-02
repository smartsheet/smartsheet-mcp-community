# Copilot Studio MCP Proxy

## Why this code exists

Copilot Studio custom connectors validate tool schemas returned by MCP servers, but the Smartsheet MCP server returns schemas that Copilot Studio cannot handle in two ways:

1. **Numeric `exclusiveMinimum`/`exclusiveMaximum`** — not supported by Copilot Studio's schema validator.
2. **Polymorphic cell `value` field** — a single field that can be a string, boolean, or number; Copilot Studio's strict type validation rejects it.

`CopilotStudioProxyCode.cs` is a custom connector script that sits between Copilot Studio and the Smartsheet MCP server and fixes both issues transparently.

## How it works

**`tools/list` response (Smartsheet → Copilot Studio)**

- Rewrites `exclusiveMinimum`/`exclusiveMaximum` to their inclusive `minimum`/`maximum` equivalents.
- Replaces the polymorphic `value` field on cell schemas with four explicitly-typed siblings: `stringValue`, `booleanValue`, `intValue`, and `floatValue`.

**`tools/call` request (Copilot Studio → Smartsheet)**

- Collapses whichever typed sibling (`stringValue`, `booleanValue`, etc.) was populated back into the original `value` field.
- Drops any cell left without a value to avoid Smartsheet error 1012.

All other MCP traffic is forwarded unchanged.
