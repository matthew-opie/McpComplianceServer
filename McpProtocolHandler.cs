using System.Text.Json;
using System.Text.Json.Nodes;
using ClientOnboardingLambda.Models;
using ClientOnboardingLambda.Services;

namespace McpComplianceServer;

/// <summary>
/// MCP Streamable HTTP handler: JSON-RPC on POST /mcp with optional session lifecycle
/// (initialize → notifications/initialized → tools/call). Stateless POST is supported
/// for the query Lambda client when Streamable Accept headers are omitted.
/// </summary>
public sealed class McpProtocolHandler(ComplianceToolService complianceTools, McpSessionStore sessions)
{
    private const string DefaultProtocolVersion = "2025-03-26";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public async Task HandlePostAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        var request = httpContext.Request;
        JsonObject? body;
        try
        {
            body = await request.ReadFromJsonAsync<JsonObject>(cancellationToken);
        }
        catch (JsonException)
        {
            await WriteJsonRpcAsync(httpContext, CreateError(null, -32700, "Parse error"), sessionId: null, StatusCodes.Status400BadRequest, cancellationToken);
            return;
        }

        if (body is null)
        {
            await WriteJsonRpcAsync(httpContext, CreateError(null, -32700, "Request body is required."), sessionId: null, StatusCodes.Status400BadRequest, cancellationToken);
            return;
        }

        var id = body.TryGetPropertyValue("id", out var idNode) ? idNode?.DeepClone() : null;
        var method = body.TryGetPropertyValue("method", out var methodNode)
            ? methodNode?.GetValue<string>()
            : null;

        if (string.IsNullOrWhiteSpace(method))
        {
            await WriteJsonRpcAsync(httpContext, CreateError(id, -32600, "Invalid Request: method is required."), sessionId: null, StatusCodes.Status400BadRequest, cancellationToken);
            return;
        }

        var sessionId = GetHeader(request, "Mcp-Session-Id");
        var streamableClient = IsStreamableHttpClient(request);
        var isNotification = id is null;

        try
        {
            if (method == "initialize")
            {
                var negotiatedVersion = NegotiateProtocolVersion(body);
                var newSessionId = streamableClient ? sessions.CreateSession() : null;
                var result = HandleInitialize(negotiatedVersion);
                await WriteJsonRpcAsync(httpContext, CreateSuccess(id, result), newSessionId, StatusCodes.Status200OK, cancellationToken);
                return;
            }

            if (method == "notifications/initialized")
            {
                if (streamableClient)
                {
                    if (string.IsNullOrWhiteSpace(sessionId) || !sessions.TryGet(sessionId, out _))
                    {
                        httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await httpContext.Response.WriteAsJsonAsync(new { message = "Missing or invalid Mcp-Session-Id." }, cancellationToken);
                        return;
                    }

                    sessions.MarkInitialized(sessionId!);
                }

                httpContext.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }

            if (streamableClient)
            {
                if (string.IsNullOrWhiteSpace(sessionId) || !sessions.TryGet(sessionId, out var session))
                {
                    httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                    await httpContext.Response.WriteAsJsonAsync(new { message = "Unknown MCP session." }, cancellationToken);
                    return;
                }

                if (!session!.Initialized && method is not "ping")
                {
                    httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await httpContext.Response.WriteAsJsonAsync(new { message = "Session not initialized." }, cancellationToken);
                    return;
                }
            }

            if (isNotification)
            {
                httpContext.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }

            var payload = method switch
            {
                "tools/list" => HandleToolsList(),
                "tools/call" => await HandleToolsCallAsync(body, cancellationToken),
                "ping" => new { },
                _ => throw new McpProtocolException(-32601, $"Method not found: {method}")
            };

            await WriteJsonRpcAsync(httpContext, CreateSuccess(id, payload), sessionId, StatusCodes.Status200OK, cancellationToken);
        }
        catch (McpProtocolException ex)
        {
            await WriteJsonRpcAsync(httpContext, CreateError(id, ex.Code, ex.Message), sessionId, StatusCodes.Status200OK, cancellationToken);
        }
        catch (Exception ex)
        {
            await WriteJsonRpcAsync(httpContext, CreateError(id, -32603, ex.Message), sessionId, StatusCodes.Status200OK, cancellationToken);
        }
    }

    private static async Task WriteJsonRpcAsync(
        HttpContext httpContext,
        object body,
        string? sessionId,
        int statusCode,
        CancellationToken cancellationToken)
    {
        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.ContentType = "application/json";
        httpContext.Response.Headers["MCP-Protocol-Version"] = DefaultProtocolVersion;

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            httpContext.Response.Headers["Mcp-Session-Id"] = sessionId;
        }

        await httpContext.Response.WriteAsJsonAsync(body, JsonOptions, cancellationToken);
    }

    public IResult HandleGetSse(HttpRequest request, CancellationToken cancellationToken)
    {
        var sessionId = GetHeader(request, "Mcp-Session-Id");
        if (string.IsNullOrWhiteSpace(sessionId) || !sessions.TryGet(sessionId, out _))
        {
            return Results.NotFound(new { message = "Unknown MCP session." });
        }

        return Results.Stream(
            async stream =>
            {
                await using var writer = new StreamWriter(stream);
                await writer.WriteLineAsync(": mcp-compliance-server connected");
                await writer.FlushAsync();

                while (!cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
                    await writer.WriteLineAsync(": keepalive");
                    await writer.FlushAsync();
                }
            },
            contentType: "text/event-stream");
    }

    public IResult HandleDeleteSession(HttpRequest request)
    {
        var sessionId = GetHeader(request, "Mcp-Session-Id");
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            sessions.Remove(sessionId);
        }

        return Results.Ok(new { success = true });
    }

    private static string NegotiateProtocolVersion(JsonObject body)
    {
        if (body.TryGetPropertyValue("params", out var paramsNode)
            && paramsNode is JsonObject parameters
            && parameters.TryGetPropertyValue("protocolVersion", out var versionNode))
        {
            var requested = versionNode?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(requested))
            {
                return requested;
            }
        }

        return DefaultProtocolVersion;
    }

    private static object HandleInitialize(string protocolVersion) => new
    {
        protocolVersion,
        capabilities = new { tools = new { } },
        serverInfo = new
        {
            name = "mcp-compliance-server",
            version = "1.0.0"
        }
    };

    private static object HandleToolsList() => new
    {
        tools = new object[]
        {
            Tool("verify_tenant_isolation", "Verify tenant data isolation boundaries.", new
            {
                type = "object",
                properties = new
                {
                    tenantId = new { type = "string" },
                    partitionKey = new { type = "string" },
                    qdrantCollection = new { type = "string" }
                },
                required = new[] { "tenantId" }
            }),
            Tool("hybrid_retrieve", "Summarize hybrid vector + BM25 retrieval stats.", new
            {
                type = "object",
                properties = new
                {
                    retrievedChunks = new { type = "integer" },
                    vectorMs = new { type = "number" }
                }
            }),
            Tool("verify_kyc_status", "Read KYC onboarding status from DynamoDB.", new
            {
                type = "object",
                properties = new { tenantId = new { type = "string" } },
                required = new[] { "tenantId" }
            }),
            Tool("check_ticker_restriction", "Check whether a ticker is restricted for the tenant.", new
            {
                type = "object",
                properties = new
                {
                    tenantId = new { type = "string" },
                    ticker = new { type = "string" }
                },
                required = new[] { "tenantId", "ticker" }
            }),
            Tool("assemble_dynamodb_context", "Summarize DynamoDB context assembly for RAG.", new
            {
                type = "object",
                properties = new
                {
                    partitionKey = new { type = "string" },
                    retrievedChunks = new { type = "integer" },
                    vectorMs = new { type = "number" }
                }
            })
        }
    };

    private async Task<object> HandleToolsCallAsync(JsonObject body, CancellationToken cancellationToken)
    {
        if (!body.TryGetPropertyValue("params", out var paramsNode) || paramsNode is not JsonObject parameters)
        {
            throw new McpProtocolException(-32602, "Invalid params for tools/call.");
        }

        var toolName = parameters.TryGetPropertyValue("name", out var nameNode)
            ? nameNode?.GetValue<string>()
            : null;
        if (string.IsNullOrWhiteSpace(toolName))
        {
            throw new McpProtocolException(-32602, "Tool name is required.");
        }

        var arguments = parameters.TryGetPropertyValue("arguments", out var argsNode) && argsNode is JsonObject args
            ? args
            : new JsonObject();

        var output = await ExecuteToolAsync(toolName, arguments, cancellationToken);
        return new
        {
            content = new[]
            {
                new { type = "text", text = output }
            },
            isError = false
        };
    }

    private async Task<string> ExecuteToolAsync(
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var tenantId = GetString(arguments, "tenantId");
        var tenant = string.IsNullOrWhiteSpace(tenantId)
            ? null
            : TenantRegistry.Find(tenantId)
              ?? throw new McpProtocolException(-32602, $"Unknown tenant: {tenantId}");

        return toolName switch
        {
            "verify_tenant_isolation" when tenant is not null =>
                await complianceTools.VerifyTenantIsolationAsync(
                    tenant,
                    new TenantDataAccessAudit(tenant),
                    cancellationToken),
            "hybrid_retrieve" =>
                await complianceTools.HybridRetrieveAsync(
                    GetInt(arguments, "retrievedChunks"),
                    ReadRetrievalTimings(arguments),
                    new TenantDataAccessAudit(tenant ?? TenantRegistry.All[0]),
                    cancellationToken),
            "verify_kyc_status" when tenant is not null =>
                await complianceTools.VerifyKycStatusAsync(tenant, cancellationToken),
            "check_ticker_restriction" when tenant is not null =>
                await complianceTools.CheckTickerRestrictionAsync(
                    tenant,
                    GetString(arguments, "ticker")
                    ?? throw new McpProtocolException(-32602, "ticker is required."),
                    cancellationToken),
            "assemble_dynamodb_context" =>
                await complianceTools.AssembleDynamoDbContextAsync(
                    GetString(arguments, "partitionKey") ?? tenant?.PartitionKey ?? string.Empty,
                    GetInt(arguments, "retrievedChunks"),
                    ReadRetrievalTimings(arguments),
                    cancellationToken),
            _ => throw new McpProtocolException(-32602, $"Unknown tool: {toolName}")
        };
    }

    private static bool IsStreamableHttpClient(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Accept", out var acceptValues))
        {
            return false;
        }

        var accept = string.Join(",", acceptValues!);
        return accept.Contains("application/json", StringComparison.OrdinalIgnoreCase)
               && accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetHeader(HttpRequest request, string name) =>
        request.Headers.TryGetValue(name, out var values) ? values.ToString() : null;

    private static object Tool(string name, string description, object inputSchema) => new
    {
        name,
        description,
        inputSchema
    };

    private static object CreateSuccess(JsonNode? id, object result) => new
    {
        jsonrpc = "2.0",
        id,
        result
    };

    private static object CreateError(JsonNode? id, int code, string message) => new
    {
        jsonrpc = "2.0",
        id,
        error = new
        {
            code,
            message
        }
    };

    private static string? GetString(JsonObject arguments, string key) =>
        arguments.TryGetPropertyValue(key, out var value) ? value?.GetValue<string>() : null;

    private static int GetInt(JsonObject arguments, string key)
    {
        if (!arguments.TryGetPropertyValue(key, out var value) || value is null)
        {
            return 0;
        }

        return value switch
        {
            JsonValue jsonValue when jsonValue.TryGetValue(out int i) => i,
            JsonValue jsonValue when jsonValue.TryGetValue(out long l) => (int)l,
            JsonValue jsonValue when jsonValue.TryGetValue(out double d) => (int)d,
            _ => int.TryParse(value.ToJsonString().Trim('"'), out var parsed) ? parsed : 0
        };
    }

    private static double GetDouble(JsonObject arguments, string key)
    {
        if (!arguments.TryGetPropertyValue(key, out var value) || value is null)
        {
            return 0;
        }

        return value switch
        {
            JsonValue jsonValue when jsonValue.TryGetValue(out double d) => d,
            JsonValue jsonValue when jsonValue.TryGetValue(out int i) => i,
            JsonValue jsonValue when jsonValue.TryGetValue(out long l) => l,
            _ => double.TryParse(value.ToJsonString().Trim('"'), out var parsed) ? parsed : 0
        };
    }

    private static bool GetBool(JsonObject arguments, string key)
    {
        if (!arguments.TryGetPropertyValue(key, out var value) || value is null)
        {
            return false;
        }

        return value switch
        {
            JsonValue jsonValue when jsonValue.TryGetValue(out bool b) => b,
            _ => bool.TryParse(value.ToJsonString().Trim('"'), out var parsed) && parsed
        };
    }

    private static RetrievalTimings ReadRetrievalTimings(JsonObject arguments)
    {
        var vectorMs = GetDouble(arguments, "vectorMs");
        var qdrantMs = GetDouble(arguments, "qdrantSearchMs");
        if (qdrantMs == 0 && vectorMs > 0)
        {
            qdrantMs = vectorMs;
        }

        return new RetrievalTimings(
            GetDouble(arguments, "embeddingMs"),
            qdrantMs,
            GetDouble(arguments, "dynamoDbAssemblyMs"),
            GetDouble(arguments, "bm25Ms"),
            GetDouble(arguments, "hybridRerankMs"),
            GetDouble(arguments, "parentAssemblyMs"),
            GetBool(arguments, "childChunksCached"),
            GetInt(arguments, "contextPayloadBytes"));
    }

    private sealed class McpProtocolException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }
}

public static class McpServerExtensions
{
    public static WebApplication MapMcpEndpoints(this WebApplication app, AppConfig config)
    {
        app.MapGet("/health", () => Results.Ok(new { success = true, service = "mcp-compliance-server" }));

        app.MapPost("/mcp", async (HttpContext httpContext, McpProtocolHandler handler, CancellationToken cancellationToken) =>
        {
            if (!IsAuthorized(httpContext.Request, config))
            {
                httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await handler.HandlePostAsync(httpContext, cancellationToken);
        });

        app.MapGet("/mcp", (HttpRequest request, McpProtocolHandler handler, CancellationToken cancellationToken) =>
        {
            if (!IsAuthorized(request, config))
            {
                return Results.Unauthorized();
            }

            return handler.HandleGetSse(request, cancellationToken);
        });

        app.MapDelete("/mcp", (HttpRequest request, McpProtocolHandler handler) =>
        {
            if (!IsAuthorized(request, config))
            {
                return Results.Unauthorized();
            }

            return handler.HandleDeleteSession(request);
        });

        return app;
    }

    private static bool IsAuthorized(HttpRequest request, AppConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.McpServerApiKey))
        {
            return true;
        }

        return request.Headers.TryGetValue("x-api-key", out var provided)
               && string.Equals(provided.ToString(), config.McpServerApiKey, StringComparison.Ordinal);
    }
}
