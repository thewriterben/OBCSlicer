using System.Text.Json;

namespace ObcSlicerMcp;

/// <summary>Minimal MCP stdio server: newline-delimited JSON-RPC 2.0, methods
/// initialize / notifications/* / tools/list / tools/call / ping. HandleMessage
/// is pure string→string so the protocol is testable without a process.</summary>
public static class McpServer
{
    public const string StrProtocolVersion = "2025-06-18";
    private const string StrServerVersion = "0.1.0";

    public static void RunLoop(TextReader oIn, TextWriter oOut)
    {
        string? strLine;
        while ((strLine = oIn.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(strLine))
                continue;
            string? strResponse = StrHandleMessage(strLine);
            if (strResponse is not null)
            {
                oOut.WriteLine(strResponse);
                oOut.Flush();
            }
        }
    }

    /// <summary>Returns the serialized response, or null for notifications. A message of
    /// the wrong shape is answered with a JSON-RPC error and never throws: an exception
    /// here leaves RunLoop and ends the server, so that message and every later one go
    /// unanswered (S21). Each member's kind is checked before the member is read.</summary>
    public static string? StrHandleMessage(string strMessage)
    {
        JsonDocument oDoc;
        try
        {
            oDoc = JsonDocument.Parse(strMessage);
        }
        catch (JsonException)
        {
            return StrError(null, -32700, "Parse error");
        }

        using (oDoc)
        {
            JsonElement oRoot = oDoc.RootElement;
            if (oRoot.ValueKind != JsonValueKind.Object)
                return StrError(null, -32600, "Invalid Request: a message must be a JSON object");

            // An id that cannot be read is answered with id null, as JSON-RPC asks.
            object? oId = null;
            if (oRoot.TryGetProperty("id", out JsonElement oIdEl) && !BTryReadId(oIdEl, out oId))
                return StrError(null, -32600, "Invalid Request: id must be a string or an integer");

            if (!BTryReadOptString(oRoot, "method", out string? strMethodRead))
                return StrError(oId, -32600, "Invalid Request: method must be a string");
            string strMethod = strMethodRead ?? "";

            if (strMethod.StartsWith("notifications/", StringComparison.Ordinal))
                return null;

            bool bHasParams = oRoot.TryGetProperty("params", out JsonElement oParams);

            switch (strMethod)
            {
                case "initialize":
                {
                    if (bHasParams && oParams.ValueKind != JsonValueKind.Object)
                        return StrError(oId, -32602, "Invalid params: initialize takes params as an object");
                    string? strPv = null;
                    if (bHasParams && !BTryReadOptString(oParams, "protocolVersion", out strPv))
                        return StrError(oId, -32602, "Invalid params: params.protocolVersion must be a string");
                    return StrResult(oId, new Dictionary<string, object?>
                    {
                        ["protocolVersion"] = strPv ?? StrProtocolVersion,
                        ["capabilities"] = new Dictionary<string, object?>
                        {
                            ["tools"] = new Dictionary<string, object?>(),
                        },
                        ["serverInfo"] = new Dictionary<string, object?>
                        {
                            ["name"] = "obcslicer-mcp",
                            ["version"] = StrServerVersion,
                        },
                    });
                }

                case "ping":
                    return StrResult(oId, new Dictionary<string, object?>());

                case "tools/list":
                    return StrResult(oId, new Dictionary<string, object?>
                    {
                        ["tools"] = Tools.ToolDefinitions(),
                    });

                case "tools/call":
                {
                    if (bHasParams && oParams.ValueKind != JsonValueKind.Object)
                        return StrError(oId, -32602, "Invalid params: tools/call takes params as an object");
                    string? strName = null;
                    if (bHasParams && !BTryReadOptString(oParams, "name", out strName))
                        return StrError(oId, -32602, "Invalid params: params.name must be a string");
                    if (strName is null)
                        return StrError(oId, -32602, "tools/call requires params.name");
                    JsonElement oArgs = oParams.TryGetProperty("arguments", out JsonElement oA)
                        ? oA : JsonDocument.Parse("{}").RootElement;
                    try
                    {
                        string strText = Tools.StrCall(strName, oArgs);
                        return StrResult(oId, OContent(strText, bError: false));
                    }
                    catch (Tools.ToolError e)
                    {
                        return StrResult(oId, OContent(e.Message, bError: true));
                    }
                    catch (Exception e)
                    {
                        // Not a refusal: a fault the tool did not expect (a record without
                        // a field it reads, a file that is not JSON, a staging folder that
                        // is a file). Uncaught, it leaves RunLoop and the process exits, so
                        // this call and every later one go unanswered. The reply names the
                        // exception's type, which is .NET's own, and not its message, which
                        // can repeat paths the caller sent (S23). The whole exception goes
                        // to stderr, where an unhandled one used to print, through
                        // DiagnosticLog, so a host that never reads stderr cannot hold up
                        // this reply. When the line is dropped, the reply says so.
                        bool bQueued = DiagnosticLog.BPost($"obcslicer-mcp: tools/call '{strName}' failed: {e}");
                        return StrResult(oId, OContent(
                            $"The tool failed with an unexpected {e.GetType().Name} and did not " +
                            "complete; it may have done part of its work first. " +
                            (bQueued
                                ? "The details are in the server's stderr."
                                : "The details were dropped because the server's stderr is not " +
                                  $"being read ({DiagnosticLog.NDropped} line(s) dropped so far)."),
                            bError: true));
                    }
                }

                default:
                    return StrError(oId, -32601, $"Method not found: {strMethod}");
            }
        }
    }

    /// <summary>Reads a JSON-RPC id. True for a string, null or a number, with the id to
    /// send back; false for any other kind (an object, an array, a boolean), which the
    /// caller answers with -32600 and id null. A number is sent back as it was written.</summary>
    private static bool BTryReadId(JsonElement oIdEl, out object? oId)
    {
        oId = null;
        switch (oIdEl.ValueKind)
        {
            case JsonValueKind.String:
                oId = oIdEl.GetString();
                return true;
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.Number:
                // Sent back exactly as written (1.0, 1e3, 2^63, 1.5): JSON-RPC asks for the same
                // value, and another spelling may not match the caller's request (1.0 sent back
                // as 1) or may match a different one (1e-30 sent back as 0). Cloned, so the id
                // outlives the message's JsonDocument.
                oId = oIdEl.Clone();
                return true;
            default:
                return false;
        }
    }

    /// <summary>Reads an optional string member of an object: true with the string, or
    /// with null when the member is absent or null; false when it holds another kind.</summary>
    private static bool BTryReadOptString(JsonElement oObject, string strKey, out string? str)
    {
        str = null;
        if (!oObject.TryGetProperty(strKey, out JsonElement oEl) || oEl.ValueKind == JsonValueKind.Null)
            return true;
        if (oEl.ValueKind != JsonValueKind.String)
            return false;
        str = oEl.GetString();
        return true;
    }

    private static Dictionary<string, object?> OContent(string strText, bool bError) => new()
    {
        ["content"] = new List<object?>
        {
            new Dictionary<string, object?> { ["type"] = "text", ["text"] = strText },
        },
        ["isError"] = bError,
    };

    private static string StrResult(object? oId, object oResult)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0", ["id"] = oId, ["result"] = oResult,
        });

    private static string StrError(object? oId, int nCode, string strMessage)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0", ["id"] = oId,
            ["error"] = new Dictionary<string, object?>
            {
                ["code"] = nCode, ["message"] = strMessage,
            },
        });
}
