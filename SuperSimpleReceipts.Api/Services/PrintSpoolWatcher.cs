using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace SuperSimpleReceipts.Api.Services
{
    public class PrintSpoolWatcher : BackgroundService
    {
        public static string DefaultSpoolDirectory
        {
            get
            {
                var env = Environment.GetEnvironmentVariable("SSRECEIPTS_SPOOL");
                if (!string.IsNullOrWhiteSpace(env)) return env;

                var systemSpool = "/var/spool/ssreceipts";
                if (Directory.Exists(systemSpool)) return systemSpool;

                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(home, ".local", "share", "ssreceipts", "spool");
            }
        }

        private readonly IServiceScopeFactory _scopes;
        private readonly ConcurrentDictionary<string, byte> _inFlight = new();

        public PrintSpoolWatcher(IServiceScopeFactory scopes)
        {
            _scopes = scopes;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var spool = DefaultSpoolDirectory;
            try
            {
                Directory.CreateDirectory(spool);
                Directory.CreateDirectory(Path.Combine(spool, "processed"));
                Directory.CreateDirectory(Path.Combine(spool, "failed"));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ Print spool not available ({spool}): {ex.Message}");
                return;
            }

            Console.WriteLine($"🖨️ Print spool watcher on {spool}");

            using var watcher = new FileSystemWatcher(spool)
            {
                Filter = "*.pdf",
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true
            };

            watcher.Created += (_, e) => _ = IngestWhenReady(e.FullPath, stoppingToken);
            watcher.Changed += (_, e) => _ = IngestWhenReady(e.FullPath, stoppingToken);

            await ScanAsync(spool, stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(8), stoppingToken);
                    await ScanAsync(spool, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task ScanAsync(string spool, CancellationToken ct)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(spool, "*.pdf", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                return;
            }

            foreach (var file in files)
            {
                if (ct.IsCancellationRequested) return;
                await IngestWhenReady(file, ct);
            }
        }

        private async Task IngestWhenReady(string path, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (!path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return;
            var dir = Path.GetDirectoryName(path);
            if (dir != null && (dir.EndsWith("processed") || dir.EndsWith("failed"))) return;
            if (!_inFlight.TryAdd(path, 0)) return;

            try
            {
                if (!await WaitForStableFile(path, ct)) return;

                byte[] bytes;
                try
                {
                    bytes = await File.ReadAllBytesAsync(path, ct);
                }
                catch
                {
                    return;
                }

                if (bytes.Length < 5) return;

                using var scope = _scopes.CreateScope();
                var ingest = scope.ServiceProvider.GetRequiredService<ReceiptIngestService>();
                var filename = Path.GetFileName(path);
                Console.WriteLine($"🖨️ Ingesting printed receipt {filename} ({bytes.Length} bytes)");
                var result = await ingest.IngestAsync(bytes, filename, "application/pdf");

                var destRoot = Path.Combine(DefaultSpoolDirectory, result.Error == null ? "processed" : "failed");
                Directory.CreateDirectory(destRoot);
                var dest = Path.Combine(destRoot, $"{DateTime.UtcNow:yyyyMMddHHmmss}-{filename}");
                try
                {
                    File.Move(path, dest, overwrite: true);
                }
                catch
                {
                    try { File.Delete(path); } catch { }
                }

                if (result.Error != null)
                {
                    Console.WriteLine($"❌ Print ingest failed for {filename}: {result.Error}");
                }
                else if (result.Duplicate)
                {
                    Console.WriteLine($"♻️ Printed file {filename} was already in history.");
                }
                else
                {
                    Console.WriteLine($"✅ Printed receipt queued in inbox: {result.Id}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ Print spool ingest error: {ex.Message}");
                try
                {
                    var failedDir = Path.Combine(DefaultSpoolDirectory, "failed");
                    Directory.CreateDirectory(failedDir);
                    File.Move(path, Path.Combine(failedDir, $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Path.GetFileName(path)}"), overwrite: true);
                }
                catch { }
            }
            finally
            {
                _inFlight.TryRemove(path, out _);
            }
        }

        private static async Task<bool> WaitForStableFile(string path, CancellationToken ct)
        {
            long last = -1;
            for (int i = 0; i < 20; i++)
            {
                if (ct.IsCancellationRequested) return false;
                if (!File.Exists(path)) return false;
                long size;
                try { size = new FileInfo(path).Length; }
                catch { return false; }

                if (size > 0 && size == last)
                {
                    try
                    {
                        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                        return fs.Length > 0;
                    }
                    catch (IOException)
                    {
                        // still being written
                    }
                }
                last = size;
                await Task.Delay(250, ct);
            }
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
    }
}
