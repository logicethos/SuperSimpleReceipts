using System.Net;
using System.Text;
using System.Text.Json;
using SSReceipts.Core.Agent;
using SSReceipts.Core.Rules;

namespace SSReceipts.Desktop.Mcp;

/// <summary>
/// Loopback MCP server. The bridge agent calls it. Mutating tools wait on the approval broker
/// and do not run until the person clicks Approve. Reads go through the app tool host, not a database connection.
/// </summary>
public sealed class LocalMcpServer : IAsyncDisposable
{
    private static readonly HashSet<string> Mutations = new(StringComparer.Ordinal)
    {
        "delete_inbox_item", "submit_to_kashflow", "accept_match", "reject_match",
        "edit_totals", "save_customer_rule", "reset_customer_rule", "propose_rule_change"
    };

    private readonly IAgentToolHost _tools;
    private readonly ApprovalBroker _approvals;
    private readonly HttpListener _listener = new();
    private CancellationTokenSource? _stop;
    private Task? _loop;

    public LocalMcpServer(IAgentToolHost tools, ApprovalBroker approvals)
    {
        _tools = tools;
        _approvals = approvals;
    }

    public string Url { get; private set; } = "";

    public void Start()
    {
        var port = FreePort();
        Url = $"http://127.0.0.1:{port}/mcp";
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => ListenAsync(_stop.Token));
    }

    public async ValueTask DisposeAsync()
    {
        _stop?.Cancel();
        _listener.Close();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); }
            catch { /* listener closed */ }
        }
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(context), cancellationToken);
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            if (context.Request.HttpMethod == "GET")
            {
                context.Response.StatusCode = 405;
                context.Response.Close();
                return;
            }
            using var reader = new StreamReader(context.Request.InputStream);
            var text = await reader.ReadToEndAsync().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                await WriteJson(context, 202, "");
                return;
            }
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            var method = root.TryGetProperty("method", out var methodValue) ? methodValue.GetString() : null;
            JsonElement? id = root.TryGetProperty("id", out var idValue) ? idValue : null;
            if (method == "notifications/initialized" || id is null)
            {
                await WriteJson(context, 202, "");
                return;
            }
            var result = method switch
            {
                "initialize" => Initialize(),
                "tools/list" => Tools(),
                "tools/call" => await CallAsync(root).ConfigureAwait(false),
                _ => Error(-32601, "Unknown method")
            };
            var response = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = IdOf(id.Value), result });
            await WriteJson(context, 200, response).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var response = JsonSerializer.Serialize(new { jsonrpc = "2.0", error = new { code = -32603, message = ex.Message } });
            try { await WriteJson(context, 200, response).ConfigureAwait(false); }
            catch { /* the client went away */ }
        }
    }

    private static object Initialize() => new
    {
        protocolVersion = "2025-03-26",
        capabilities = new { tools = new { } },
        serverInfo = new { name = "ssreceipts", version = "1.0" }
    };

    private static object Tools() => new
    {
        tools = new object[]
        {
            Tool("list_receipts", "List inbox receipts through the app. Does not open the database.", """{"type":"object","properties":{}}"""),
            Tool("get_receipt", "Read one inbox receipt by id.", """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}"""),
            Tool("list_effective_rules", "List effective reconciliation rules for the current customer.", """{"type":"object","properties":{}}"""),
            Tool("search_rules", "Search the merged rule book by key, category, or definition text. Does not write.", """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}"""),
            Tool("get_rule", "Read one merged rule and its customer version history. Does not write.", """{"type":"object","properties":{"ruleKey":{"type":"string"}},"required":["ruleKey"]}"""),
            Tool("propose_rule_change", "Propose add, edit, disable, or delete. Nothing is written until the user clicks Approve. Approve stores a new customer version and does not change shipped defaults.", """{"type":"object","properties":{"action":{"type":"string"},"ruleKey":{"type":"string"},"category":{"type":"string"},"module":{"type":"string"},"matchPattern":{"type":"string"},"kashFlowCode":{"type":"string"},"supplier":{"type":"string"},"vatRate":{"type":"string"},"mode":{"type":"string"},"description":{"type":"string"},"note":{"type":"string"}},"required":["action","ruleKey"]}"""),
            Tool("delete_inbox_item", "Remove an inbox receipt. Waits for Approve. Does not call KashFlow.", """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}"""),
            Tool("submit_to_kashflow", "Post a receipt through the app confirm API. Waits for Approve.", """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}"""),
            Tool("accept_match", "Remember the supplier match. Waits for Approve.", """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}"""),
            Tool("reject_match", "Reject the supplier match. Waits for Approve.", """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}"""),
            Tool("edit_totals", "Change net, VAT, and total. Waits for Approve.", """{"type":"object","properties":{"id":{"type":"string"},"net":{"type":"number"},"vat":{"type":"number"},"total":{"type":"number"}},"required":["id","net","vat","total"]}"""),
            Tool("save_customer_rule", "Save a customer rule overlay. Waits for Approve. Never writes the default layer.", """{"type":"object","properties":{"ruleKey":{"type":"string"},"category":{"type":"string"},"definition":{"type":"object"},"disabled":{"type":"boolean"},"note":{"type":"string"}},"required":["ruleKey","category"]}"""),
            Tool("reset_customer_rule", "Remove a customer overlay so the default rule applies. Waits for Approve.", """{"type":"object","properties":{"ruleKey":{"type":"string"}},"required":["ruleKey"]}""")
        }
    };

    private async Task<object> CallAsync(JsonElement root)
    {
        var name = root.GetProperty("params").GetProperty("name").GetString() ?? "";
        var arguments = root.GetProperty("params").TryGetProperty("arguments", out var args) ? args : default;
        if (!Mutations.Contains(name))
        {
            var text = name switch
            {
                "list_receipts" => await _tools.ListReceiptsAsync().ConfigureAwait(false),
                "get_receipt" => await _tools.GetReceiptAsync(Arg(arguments, "id") ?? "", default).ConfigureAwait(false),
                "list_effective_rules" => await _tools.ListRulesAsync().ConfigureAwait(false),
                "search_rules" => await _tools.SearchRulesAsync(Arg(arguments, "query") ?? "", default).ConfigureAwait(false),
                "get_rule" => await _tools.GetRuleAsync(Arg(arguments, "ruleKey") ?? "", default).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"Unknown tool {name}.")
            };
            return Content(text, false);
        }

        AgentMutation mutation;
        try
        {
            mutation = name == "propose_rule_change"
                ? await _tools.ProposeRuleChangeAsync(new RuleChangeRequest(
                    Arg(arguments, "action") ?? "",
                    Arg(arguments, "ruleKey") ?? "",
                    Arg(arguments, "category"),
                    Arg(arguments, "module"),
                    Arg(arguments, "matchPattern"),
                    Arg(arguments, "kashFlowCode"),
                    Arg(arguments, "supplier"),
                    Arg(arguments, "vatRate"),
                    Arg(arguments, "mode"),
                    Arg(arguments, "description"),
                    Arg(arguments, "note")), default).ConfigureAwait(false)
                : Build(name, arguments);
        }
        catch (ArgumentException ex)
        {
            return Content(ex.Message, true);
        }
        var approved = await _approvals.RequestAsync(new PendingApproval
        {
            CallId = Guid.NewGuid().ToString("n"),
            Mutation = mutation
        }).ConfigureAwait(false);
        if (!approved) return Content("The user denied this action. Nothing was changed.", true);
        var result = await _tools.ExecuteAsync(mutation).ConfigureAwait(false);
        return Content(result, false);
    }

    private AgentMutation Build(string name, JsonElement arguments)
    {
        var id = Arg(arguments, "id");
        if (name == "edit_totals")
        {
            return new AgentMutation(name, "Edit totals", $"{id} net {Arg(arguments, "net")} vat {Arg(arguments, "vat")} total {Arg(arguments, "total")}", id,
                DecimalArg(arguments, "net"), DecimalArg(arguments, "vat"), DecimalArg(arguments, "total"));
        }
        if (name is "save_customer_rule" or "reset_customer_rule")
        {
            var key = Arg(arguments, "ruleKey") ?? "";
            var category = Arg(arguments, "category") ?? key.Split('.')[0];
            string? definition = null;
            if (arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("definition", out var definitionValue) && definitionValue.ValueKind == JsonValueKind.Object)
                definition = definitionValue.GetRawText();
            var disabled = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("disabled", out var disabledValue) && disabledValue.ValueKind == JsonValueKind.True;
            var draft = new CustomerRuleDraft(_tools.CustomerId, key, category, definition, disabled, "agent", Arg(arguments, "note"));
            var title = name == "reset_customer_rule" ? "Reset rule" : disabled ? "Disable rule" : "Save customer rule";
            return new AgentMutation(name, title, key, Rule: draft);
        }
        var titles = new Dictionary<string, string>
        {
            ["delete_inbox_item"] = "Delete receipt",
            ["submit_to_kashflow"] = "Submit to KashFlow",
            ["accept_match"] = "Accept match",
            ["reject_match"] = "Reject match"
        };
        return new AgentMutation(name, titles.GetValueOrDefault(name, name), id ?? "", id);
    }

    private static object Tool(string name, string description, string schemaJson)
        => new { name, description, inputSchema = JsonSerializer.Deserialize<JsonElement>(schemaJson) };

    private static object Content(string text, bool error) => new
    {
        content = new[] { new { type = "text", text } },
        isError = error
    };

    private static object Error(int code, string message) => new { code, message };

    private static string? Arg(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static decimal DecimalArg(JsonElement arguments, string name)
    {
        var text = Arg(arguments, name) ?? "0";
        return decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static object IdOf(JsonElement id)
        => id.ValueKind == JsonValueKind.Number ? id.GetInt64() : id.GetString() ?? "";

    private static async Task WriteJson(HttpListenerContext context, int status, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.StatusCode = status;
        if (bytes.Length > 0)
        {
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        context.Response.Close();
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
