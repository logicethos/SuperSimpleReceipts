using Microsoft.EntityFrameworkCore;
using SuperSimpleReceipts.Api.Models;

namespace SuperSimpleReceipts.Api.Services
{
    /// <summary>
    /// Inbox queue shared by the HTTP API and the MCP tools.
    /// Remove deletes the inbox row and queues purchase_invoice.removed when a webhook URL is configured.
    /// It never calls KashFlow.
    /// </summary>
    public class InboxService
    {
        private readonly AppDbContext _db;
        private readonly IPurchaseInvoiceWebhook _webhook;

        public InboxService(AppDbContext db, IPurchaseInvoiceWebhook webhook)
        {
            _db = db;
            _webhook = webhook;
        }

        public async Task<List<InboxItem>> ListAsync(CancellationToken cancellationToken = default)
        {
            Console.WriteLine("📥 API: Fetching inbox...");
            return await _db.InboxItems
                .OrderByDescending(i => i.DateAdded)
                .ToListAsync(cancellationToken);
        }

        public async Task<InboxItem?> FindAsync(string id, CancellationToken cancellationToken = default)
        {
            return await _db.InboxItems.FindAsync(new object[] { id }, cancellationToken);
        }

        public async Task<InboxItem?> RemoveAsync(string id, CancellationToken cancellationToken = default)
        {
            Console.WriteLine($"🗑️ API: Deleting inbox item {id}...");
            var item = await FindAsync(id, cancellationToken);
            if (item == null) return null;

            _db.InboxItems.Remove(item);
            await _db.SaveChangesAsync(cancellationToken);
            Console.WriteLine("✅ API: Item deleted.");
            try
            {
                _webhook.Publish(PurchaseInvoiceWebhookPayload.Removed(item, DateTime.UtcNow));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ API: Webhook was not queued: {ex.Message}");
            }
            return item;
        }
    }
}
