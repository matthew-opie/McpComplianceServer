# MCP Compliance Server

Standalone [Model Context Protocol](https://modelcontextprotocol.io/) server exposing onboarding compliance tools over **Streamable HTTP** (JSON-RPC on `POST /mcp`). Callable from Cursor, the query Lambda, or any MCP client.

## Tools

| Tool | Purpose |
|------|---------|
| `verify_tenant_isolation` | Confirms partition/collection boundaries for a tenant |
| `hybrid_retrieve` | Summarizes BM25 + dense retrieval stats |
| `verify_kyc_status` | Reads KYC record from DynamoDB |
| `check_ticker_restriction` | Checks restricted ticker list for a tenant |
| `assemble_dynamodb_context` | Summarizes DynamoDB context assembly for RAG |

Tool logic is shared with [`ClientOnboardingLambda`](https://github.com/matthew-opie/ClientOnboardingLambda) via project reference (`ComplianceToolService`).

## Architecture

```
MCP client (Cursor / query Lambda)
        │  POST /mcp  (initialize → tools/list → tools/call)
        ▼
McpComplianceServer (Lambda Function URL)
        │
        ├─ McpProtocolHandler  — JSON-RPC + session headers
        └─ ComplianceToolService → DynamoDB
```

| Setting | Value |
|---------|-------|
| Runtime | .NET 10 ASP.NET Core on Lambda |
| Invoke mode | BUFFERED (Function URL) |
| Endpoint | `POST /mcp`, `GET /mcp` (SSE listener), `GET /health` |

## Prerequisites

Clone adjacent to the shared library:

```
lambdas/
├── ClientOnboardingLambda/
└── mcp-compliance-server/
```

## Environment variables

| Variable | Required | Description |
|----------|----------|-------------|
| `DYNAMODB_TABLE_NAME` | No | Default `OnboardingPlatform` |
| `MCP_SERVER_API_KEY` | No | If set, clients must send `x-api-key` |

## Deploy

```powershell
cd mcp-compliance-server
dotnet lambda deploy-function McpComplianceServer
```

Create a public Function URL, then set on the query Lambda:

```
MCP_SERVER_URL=https://<your-mcp-url>
```

## Cursor configuration

```json
{
  "mcpServers": {
    "onboarding-compliance": {
      "url": "https://<your-mcp-url>/mcp"
    }
  }
}
```

## External client test

```powershell
# From blazor-portfolio-2026 repo
.\scripts\test-mcp-external-client.ps1
```

## Protocol notes

- **Streamable HTTP clients** (Cursor): send `Accept: application/json, text/event-stream`, complete `initialize` + `notifications/initialized`, use `Mcp-Session-Id` on follow-up calls.
- **Stateless clients** (query Lambda `McpClientRouter`): plain `POST /mcp` with `tools/call` works without a session when Streamable Accept headers are omitted.

## Local build

```powershell
dotnet build
```
