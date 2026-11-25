using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using SuperSimpleReceipts.Api.Services;

namespace SuperSimpleReceipts.Api.Mcp
{
    [McpServerToolType]
    public class ReceiptMcpTools
    {
        public static JsonSerializerOptions SerializerOptions { get; } = new(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        };

        [McpServerTool(Name = "list_inbox", UseStructuredContent = true)]
        [Description("List purchase invoices waiting in the inbox, newest first. Same queue as GET /api/receipts/inbox, without the file bytes. Each item includes instructions when the submitter provided them. Does not call KashFlow.")]
        public static async Task<InboxListResponse> ListInbox(
            InboxService inbox,
            CancellationToken cancellationToken = default)
        {
            var items = await inbox.ListAsync(cancellationToken);
            return new InboxListResponse
            {
                Count = items.Count,
                Items = items.Select(i => new InboxListItem
                {
                    Id = i.Id,
                    Filename = i.Filename,
                    DateAdded = i.DateAdded,
                    ModelUsed = i.ExtractedModel,
                    HasExtraction = !string.IsNullOrEmpty(i.ExtractedData),
                    Instructions = string.IsNullOrWhiteSpace(i.Instructions) ? null : i.Instructions
                }).ToList()
            };
        }

        [McpServerTool(Name = "submit_purchase_invoice", UseStructuredContent = true)]
        [Description("Queue a purchase-invoice PDF in the inbox using the same ingest path as POST /api/receipts/analyze. Optional instructions are stored on the inbox item and shown in the review UI. Does not post the invoice or the instructions to KashFlow.")]
        public static async Task<SubmitPurchaseInvoiceResponse> SubmitPurchaseInvoice(
            ReceiptIngestService ingest,
            InboxService inbox,
            [Description("Original file name of the PDF.")] string filename,
            [Description("Base64-encoded PDF bytes.")] string pdf_base64,
            [Description("Run extraction again when this file is already in the inbox.")] bool force_reprocess = false,
            [Description("Optional free-text note for the person reviewing this invoice. Shown in the inbox before posting. Not sent to KashFlow. Example: Enter as -£118.30 in GBP, same supplier and nominal as the original Cursor Pro receipt.")] string? instructions = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(pdf_base64))
                throw new McpException("No file data provided.");

            byte[] fileBytes;
            try
            {
                fileBytes = Convert.FromBase64String(pdf_base64);
            }
            catch (FormatException)
            {
                throw new McpException("pdf_base64 is not valid base64.");
            }

            if (string.IsNullOrWhiteSpace(filename)) filename = "printed-receipt.pdf";

            var result = await ingest.IngestAsync(
                fileBytes,
                filename,
                "application/pdf",
                id: null,
                modelId: null,
                force: force_reprocess,
                instructions: instructions);

            if (!string.IsNullOrEmpty(result.Error) && string.IsNullOrEmpty(result.Id))
                throw new McpException(result.Error);

            if (result.Duplicate)
            {
                var receipt = result.ReceiptId.HasValue
                    ? $" KashFlow receipt {result.ReceiptId.Value}."
                    : "";
                var location = string.IsNullOrEmpty(result.Location) ? "history" : result.Location;
                return new SubmitPurchaseInvoiceResponse
                {
                    Status = "already_processed",
                    InboxId = null,
                    Filename = filename,
                    Extracted = result.Error == null && result.Data != null,
                    Message = $"Already processed ({location}).{receipt} Not added to the inbox."
                };
            }

            var queuedName = filename;
            if (!string.IsNullOrEmpty(result.Id))
            {
                var stored = await inbox.FindAsync(result.Id, cancellationToken);
                if (!string.IsNullOrEmpty(stored?.Filename)) queuedName = stored.Filename;
            }
            var extracted = result.Error == null && result.Data != null;
            string message;
            if (!string.IsNullOrEmpty(result.Error))
                message = $"Queued in the inbox, but extraction failed: {result.Error}";
            else if (force_reprocess)
                message = "Re-processed and queued in the inbox for review.";
            else
                message = "Queued in the inbox for review.";

            return new SubmitPurchaseInvoiceResponse
            {
                Status = "queued",
                InboxId = result.Id,
                Filename = queuedName,
                Extracted = extracted,
                Message = message
            };
        }

        [McpServerTool(Name = "remove_inbox", UseStructuredContent = true)]
        [Description("Remove a purchase invoice from the SSReceipts inbox by id (from list_inbox). Does not delete history/processed invoices.")]
        public static Task<RemoveInboxItemResponse> RemoveInbox(
            InboxService inbox,
            [Description("Inbox item id returned by list_inbox or submit_purchase_invoice.")] string id,
            CancellationToken cancellationToken = default)
            => RemoveInboxItem(inbox, id, cancellationToken);

        [McpServerTool(Name = "remove_inbox_item", UseStructuredContent = true)]
        [Description("Remove one row from the inbox. Same deletion as DELETE /api/receipts/inbox/{id}. Does not call KashFlow or change posted receipts.")]
        public static async Task<RemoveInboxItemResponse> RemoveInboxItem(
            InboxService inbox,
            [Description("Inbox item id returned by list_inbox or submit_purchase_invoice.")] string id,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new McpException("Inbox item id is required.");

            var removed = await inbox.RemoveAsync(id, cancellationToken);
            if (removed == null)
                throw new McpException($"Inbox item '{id}' was not found.");

            return new RemoveInboxItemResponse
            {
                Status = "removed",
                Id = removed.Id,
                Filename = removed.Filename
            };
        }
    }

    public sealed class InboxListResponse
    {
        [JsonPropertyName("count")]
        public int Count { get; init; }

        [JsonPropertyName("items")]
        public required List<InboxListItem> Items { get; init; }
    }

    public sealed class InboxListItem
    {
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("filename")]
        public string? Filename { get; init; }

        [JsonPropertyName("date_added")]
        public DateTime DateAdded { get; init; }

        [JsonPropertyName("model_used")]
        public string? ModelUsed { get; init; }

        [JsonPropertyName("has_extraction")]
        public bool HasExtraction { get; init; }

        [JsonPropertyName("instructions")]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public string? Instructions { get; init; }
    }

    public sealed class SubmitPurchaseInvoiceResponse
    {
        [JsonPropertyName("status")]
        public required string Status { get; init; }

        [JsonPropertyName("inbox_id")]
        public string? InboxId { get; init; }

        [JsonPropertyName("filename")]
        public string? Filename { get; init; }

        [JsonPropertyName("extracted")]
        public bool Extracted { get; init; }

        [JsonPropertyName("message")]
        public required string Message { get; init; }
    }

    public sealed class RemoveInboxItemResponse
    {
        [JsonPropertyName("status")]
        public required string Status { get; init; }

        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("filename")]
        public string? Filename { get; init; }
    }
}
