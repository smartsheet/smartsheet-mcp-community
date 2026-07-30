# Copilot Studio MCP Proxy

## Why this code exists

Copilot Studio custom connectors cannot reliably handle arrays of objects as tool inputs, and their strict type validation rejects polymorphic fields. The Smartsheet MCP server uses both patterns.

`CopilotStudioProxyCode.cs` is a custom connector script that sits between Copilot Studio and the Smartsheet MCP server and fixes these issues transparently.

## How it works

**`tools/list` response (Smartsheet → Copilot Studio)**

- Collapses every "array of objects" parameter into a single string parameter (the LLM supplies a JSON-encoded array).
- Replaces the polymorphic `value` field on cell schemas with four explicitly-typed siblings: `stringValue`, `booleanValue`, `intValue`, and `floatValue`.

**`tools/call` request (Copilot Studio → Smartsheet)**

- Parses JSON-encoded array strings back into real arrays before forwarding (reverses the flattening above).
- Collapses whichever typed sibling (`stringValue`, `booleanValue`, etc.) was populated back into the original `value` field.
- Drops any cell left without a value to avoid Smartsheet error 1012.

All other MCP traffic is forwarded unchanged.
