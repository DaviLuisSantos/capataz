using System.Text.Json;
using Capataz.Core.Approvals;
using Microsoft.AspNetCore.Mvc;

namespace Capataz.Server;

/// <summary>
/// Two doors of the MCP approvals. <c>/mcp-approval</c> is a tiny MCP server the CLI of a worker calls to ask for a
/// permission (it needs the token of the run). <c>/jobs/{id}/approvals/{approvalId}</c> is where the user answers.
/// </summary>
public static class ApprovalEndpoints
{
    public static IEndpointRouteBuilder MapApprovalEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(McpApprovalBroker.Path, AskAsync);
        app.MapPost("/jobs/{id}/approvals/{approvalId}", Decide);
        return app;
    }

    /// <summary>The body of <c>POST /jobs/{id}/approvals/{approvalId}</c>.</summary>
    public sealed record DecideRequest(bool? Allow);

    private static IResult Decide(string id, string approvalId, [FromBody] DecideRequest? body, McpApprovalBroker broker)
    {
        if (body?.Allow is not { } allow)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["allow"] = ["Informe true ou false."] });
        return broker.Decide(id, approvalId, allow) == McpDecideStatus.Ok
            ? Results.Ok(new { allow })
            : Results.Problem(statusCode: 409, title: "Approval not pending.",
                detail: "Este pedido de aprovação já foi respondido ou não vale mais.");
    }

    private static async Task<IResult> AskAsync(HttpContext context, McpApprovalBroker broker)
    {
        const string scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : "";
        if (!broker.IsKnown(token))
            return Results.StatusCode(StatusCodes.Status401Unauthorized);

        JsonElement message;
        try
        {
            message = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        if (message.ValueKind != JsonValueKind.Object)
            return Results.BadRequest();

        // A notification has no id and gets no answer.
        if (!message.TryGetProperty("id", out var id))
            return Results.StatusCode(StatusCodes.Status202Accepted);

        var args = message.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        switch (Text(message, "method"))
        {
            case "initialize":
                return Result(id, new
                {
                    protocolVersion = Text(args, "protocolVersion") ?? "2025-11-25",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = McpAccess.ApprovalServer, version = "1.0" },
                });
            case "ping":
                return Result(id, new { });
            case "tools/list":
                return Result(id, new
                {
                    tools = new[]
                    {
                        new
                        {
                            name = McpAccess.ApprovalTool,
                            description = "Asks the user to allow a tool call.",
                            inputSchema = new
                            {
                                type = "object",
                                properties = new { tool_name = new { type = "string" }, input = new { type = "object" } },
                                required = new[] { "tool_name", "input" },
                            },
                        },
                    },
                });
            case "tools/call":
                return await CallAsync(id, args, token, broker, context.RequestAborted);
            default:
                return Json(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found." } });
        }
    }

    private static async Task<IResult> CallAsync(
        JsonElement id, JsonElement args, string token, McpApprovalBroker broker, CancellationToken ct)
    {
        if (Text(args, "name") != McpAccess.ApprovalTool
            || !args.TryGetProperty("arguments", out var call) || call.ValueKind != JsonValueKind.Object
            || Text(call, "tool_name") is not { Length: > 0 } tool
            || !call.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object)
            return Json(new { jsonrpc = "2.0", id, error = new { code = -32602, message = "Invalid params." } });

        var answer = await broker.RequestAsync(token, tool, input, ct);
        // The format the Claude CLI expects from --permission-prompt-tool, as text inside the tool result.
        var decision = answer.Allow
            ? JsonSerializer.Serialize(new { behavior = "allow", updatedInput = input })
            : JsonSerializer.Serialize(new { behavior = "deny", message = answer.Message ?? "Recusado." });
        return Result(id, new { content = new[] { new { type = "text", text = decision } } });
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IResult Result(JsonElement id, object result) => Json(new { jsonrpc = "2.0", id, result });

    // Own options: the JSON settings of the server could change the names of the MCP protocol.
    private static IResult Json(object body) => Results.Text(JsonSerializer.Serialize(body), "application/json");
}
