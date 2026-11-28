using System.Runtime.CompilerServices;
using System.Text.Json;
using SSReceipts.Core.Rules;

namespace SSReceipts.Core.Agent;

public enum AgentEventKind
{
    Text,
    Status,
    Settled,
    Error
}

public sealed record AgentEvent(AgentEventKind Kind, string Text);

public interface IAgentClient : IAsyncDisposable
{
    string Mode { get; }
    IAsyncEnumerable<AgentEvent> SendAsync(string message, CancellationToken cancellationToken = default);
}

/// <summary>
/// Works with no Cursor credentials. Mutating phrases park on <see cref="ApprovalBroker"/>
/// and run only after Approve.
/// </summary>
public sealed class StubAgentClient : IAgentClient
{
    private readonly IAgentToolHost _tools;
    private readonly ApprovalBroker _approvals;
    private readonly TimeSpan _chunkDelay;

    public StubAgentClient(IAgentToolHost tools, ApprovalBroker approvals, TimeSpan? chunkDelay = null)
    {
        _tools = tools;
        _approvals = approvals;
        _chunkDelay = chunkDelay ?? TimeSpan.FromMilliseconds(20);
    }

    public string Mode => "stub";

    public async IAsyncEnumerable<AgentEvent> SendAsync(string message, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var text = message.Trim();
        var lower = text.ToLowerInvariant();
        if (TryParseMutation(text, lower, out var mutation))
        {
            yield return new AgentEvent(AgentEventKind.Status, $"Waiting for approval: {mutation.Title}");
            var approved = await _approvals.RequestAsync(new PendingApproval
            {
                CallId = Guid.NewGuid().ToString("n"),
                Mutation = mutation
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            var result = approved
                ? await _tools.ExecuteAsync(mutation, cancellationToken).ConfigureAwait(false)
                : "Denied. Nothing was changed.";
            await foreach (var piece in Stream(result, cancellationToken).ConfigureAwait(false))
                yield return piece;
            yield return new AgentEvent(AgentEventKind.Settled, approved ? "done" : "denied");
            yield break;
        }

        string reply;
        if (lower.StartsWith("propose "))
        {
            RuleChangeRequest? request = TryParseProposal(text);
            if (request is null)
            {
                yield return new AgentEvent(AgentEventKind.Error, "Say propose edit <rule> vat <rate>, propose disable <rule>, propose delete <rule>, or propose add <rule> <module>.");
                yield break;
            }
            AgentMutation? proposal = null;
            string? proposalError = null;
            try
            {
                proposal = await _tools.ProposeRuleChangeAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                proposalError = ex.Message;
            }
            if (proposalError is not null || proposal is null)
            {
                yield return new AgentEvent(AgentEventKind.Error, proposalError ?? "The proposal was not created.");
                yield break;
            }
            yield return new AgentEvent(AgentEventKind.Status, $"Waiting for approval: {proposal.Title}");
            var approved = await _approvals.RequestAsync(new PendingApproval
            {
                CallId = Guid.NewGuid().ToString("n"),
                Mutation = proposal
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            var result = approved
                ? await _tools.ExecuteAsync(proposal, cancellationToken).ConfigureAwait(false)
                : "Rejected. Nothing was written.";
            await foreach (var piece in Stream(result, cancellationToken).ConfigureAwait(false))
                yield return piece;
            yield return new AgentEvent(AgentEventKind.Settled, approved ? "done" : "denied");
            yield break;
        }

        if (lower.StartsWith("rule "))
            reply = await _tools.GetRuleAsync(text[5..].Trim(), cancellationToken).ConfigureAwait(false);
        else if (lower.Contains("rule"))
            reply = await _tools.ListRulesAsync(cancellationToken).ConfigureAwait(false);
        else if (lower.Contains("inbox") || lower.Contains("receipt") || lower.Contains("list"))
            reply = await _tools.ListReceiptsAsync(cancellationToken).ConfigureAwait(false);
        else
            reply = "Stub assistant. I can list receipts and rules. Ask 'rule <key>' for one rule and its history. 'propose edit', 'propose disable', 'propose delete', and 'propose add' wait for Approve and write a new customer version only. Sign in with a Cursor API key to use the SDK bridge.";

        await foreach (var piece in Stream(reply, cancellationToken).ConfigureAwait(false))
            yield return piece;
        yield return new AgentEvent(AgentEventKind.Settled, "done");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private bool TryParseMutation(string text, string lower, out AgentMutation mutation)
    {
        mutation = new AgentMutation("noop", "", "");
        if (lower.StartsWith("delete "))
        {
            var id = text[7..].Trim();
            mutation = new AgentMutation("delete_inbox_item", "Delete receipt", id, id);
            return true;
        }
        if (lower.StartsWith("submit "))
        {
            var id = text[7..].Trim();
            mutation = new AgentMutation("submit_to_kashflow", "Submit to KashFlow", id, id);
            return true;
        }
        if (lower.StartsWith("accept "))
        {
            var id = text[7..].Trim();
            mutation = new AgentMutation("accept_match", "Accept match", id, id);
            return true;
        }
        if (lower.StartsWith("reject "))
        {
            var id = text[7..].Trim();
            mutation = new AgentMutation("reject_match", "Reject match", id, id);
            return true;
        }
        if (lower.StartsWith("edit "))
        {
            var parts = text[5..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4) return false;
            mutation = new AgentMutation(
                "edit_totals",
                "Edit totals",
                $"{parts[0]} net {parts[1]} vat {parts[2]} total {parts[3]}",
                parts[0],
                decimal.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                decimal.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture),
                decimal.Parse(parts[3], System.Globalization.CultureInfo.InvariantCulture));
            return true;
        }
        if (lower.StartsWith("disable rule "))
        {
            var key = text["disable rule ".Length..].Trim();
            var draft = new CustomerRuleDraft(_tools.CustomerId, key, key.Split('.')[0], null, true, "agent", "Disabled from the assistant.");
            mutation = new AgentMutation("save_customer_rule", "Disable rule", key, Rule: draft);
            return true;
        }
        if (lower.StartsWith("reset rule "))
        {
            var key = text["reset rule ".Length..].Trim();
            mutation = new AgentMutation("reset_customer_rule", "Reset rule", key, Rule: new CustomerRuleDraft(_tools.CustomerId, key, "reset", null, false, "agent", null));
            return true;
        }
        if (lower.StartsWith("save rule "))
        {
            var rest = text["save rule ".Length..].Trim();
            var space = rest.IndexOf(' ');
            var key = space < 0 ? rest : rest[..space];
            var json = space < 0 ? """{"type":"note","description":"Customer overlay."}""" : rest[(space + 1)..];
            using var parsed = JsonDocument.Parse(json);
            var draft = new CustomerRuleDraft(_tools.CustomerId, key, key.Split('.')[0], parsed.RootElement.GetRawText(), false, "agent", null);
            mutation = new AgentMutation("save_customer_rule", "Save customer rule", key, Rule: draft);
            return true;
        }
        return false;
    }

    private static RuleChangeRequest? TryParseProposal(string text)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || !parts[0].Equals("propose", StringComparison.OrdinalIgnoreCase)) return null;
        var action = parts[1].ToLowerInvariant();
        var key = parts[2];
        if (action == "edit" && parts.Length >= 5 && parts[3].Equals("vat", StringComparison.OrdinalIgnoreCase))
            return new RuleChangeRequest(action, key, VatRate: parts[4]);
        if (action is "disable" or "delete")
            return new RuleChangeRequest(action, key);
        if (action == "add" && parts.Length >= 4)
            return new RuleChangeRequest(action, key, Module: parts[3], Category: key.Split('.')[0]);
        return null;
    }

    private async IAsyncEnumerable<AgentEvent> Stream(string text, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var step = Math.Max(12, text.Length / 8);
        for (var i = 0; i < text.Length; i += step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var piece = text.Substring(i, Math.Min(step, text.Length - i));
            yield return new AgentEvent(AgentEventKind.Text, piece);
            if (_chunkDelay > TimeSpan.Zero)
                await Task.Delay(_chunkDelay, cancellationToken).ConfigureAwait(false);
        }
    }
}
