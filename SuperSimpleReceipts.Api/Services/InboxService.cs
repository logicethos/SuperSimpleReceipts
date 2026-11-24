using Microsoft.EntityFrameworkCore;
using SuperSimpleReceipts.Api.Models;

namespace SuperSimpleReceipts.Api.Services
{
    /// <summary>
    /// Inbox queue shared by the HTTP API and the MCP tools.
    /// Remove only deletes the inbox row. It never calls KashFlow.
    /// </summary>
    public class InboxService
    {
        private readonly AppDbContext _db;

        public InboxService(AppDbContext db)
        {
            _db = db;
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
            return item;
        }
    }
}
