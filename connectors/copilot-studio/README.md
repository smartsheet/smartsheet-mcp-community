# Copilot Studio MCP Proxy

## Why this code exists

Copilot Studio custom connectors validate tool schemas returned by MCP servers, but they do not support the `exclusiveMinimum` and `exclusiveMaximum` keywords when those values are numbers. The Smartsheet MCP server uses these keywords in its `tools/list` response, which causes Copilot Studio to reject the schema.

`CopilotStudioProxyCode.cs` is a custom connector script that sits between Copilot Studio and the Smartsheet MCP server. It intercepts the `tools/list` response and rewrites any numeric `exclusiveMinimum`/`exclusiveMaximum` values to their inclusive `minimum`/`maximum` equivalents before Copilot Studio processes them. All other MCP requests are forwarded unchanged.
