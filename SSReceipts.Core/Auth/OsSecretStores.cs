using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SSReceipts.Core.Auth;

public sealed class WindowsCredentialStore : ISecretStore
{
    private const int Generic = 1;
    private const int PersistLocalMachine = 2;

    public string Kind => "windows-credential-manager";

    public Task SetAsync(string account, string secret, CancellationToken cancellationToken = default)
    {
        var bytes = Encoding.UTF8.GetBytes(secret);
        var handle = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, handle, bytes.Length);
            var credential = new NativeCredential
            {
                Type = Generic,
                TargetName = Target(account),
                CredentialBlobSize = bytes.Length,
                CredentialBlob = handle,
                Persist = PersistLocalMachine,
                UserName = "SSReceipts"
            };
            if (!CredWrite(ref credential, 0))
                throw new InvalidOperationException($"Windows Credential Manager refused the secret ({Marshal.GetLastWin32Error()}).");
        }
        finally
        {
            Marshal.FreeHGlobal(handle);
        }
        return Task.CompletedTask;
    }

    public Task<string?> GetAsync(string account, CancellationToken cancellationToken = default)
    {
        if (!CredRead(Target(account), Generic, 0, out var pointer)) return Task.FromResult<string?>(null);
        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
            if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize <= 0) return Task.FromResult<string?>(null);
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            return Task.FromResult<string?>(Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public Task DeleteAsync(string account, CancellationToken cancellationToken = default)
    {
        CredDelete(Target(account), Generic, 0);
        return Task.CompletedTask;
    }

    private static string Target(string account) => "SSReceipts/" + account;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public int Flags;
        public int Type;
        public string? TargetName;
        public string? Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredRead(string target, int type, int reserved, out IntPtr credential);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredDelete(string target, int type, int reserved);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);
}

public sealed class MacKeychainStore : ISecretStore
{
    public string Kind => "macos-keychain";

    public Task SetAsync(string account, string secret, CancellationToken cancellationToken = default)
    {
        var service = Bytes("SSReceipts");
        var accountBytes = Bytes(account);
        var secretBytes = Encoding.UTF8.GetBytes(secret);
        var found = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)service.Length, service, (uint)accountBytes.Length, accountBytes, out _, out var password, out var item);
        if (found == 0)
        {
            try
            {
                var modified = SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, (uint)secretBytes.Length, secretBytes);
                if (modified != 0) throw new InvalidOperationException($"Keychain update failed ({modified}).");
            }
            finally
            {
                SecKeychainItemFreeContent(IntPtr.Zero, password);
                SecKeychainItemFree(item);
            }
            return Task.CompletedTask;
        }

        var added = SecKeychainAddGenericPassword(IntPtr.Zero, (uint)service.Length, service, (uint)accountBytes.Length, accountBytes, (uint)secretBytes.Length, secretBytes, IntPtr.Zero);
        if (added != 0) throw new InvalidOperationException($"Keychain write failed ({added}).");
        return Task.CompletedTask;
    }

    public Task<string?> GetAsync(string account, CancellationToken cancellationToken = default)
    {
        var found = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)Bytes("SSReceipts").Length, Bytes("SSReceipts"), (uint)Bytes(account).Length, Bytes(account), out var length, out var password, out var item);
        if (found != 0) return Task.FromResult<string?>(null);
        try
        {
            var bytes = new byte[length];
            Marshal.Copy(password, bytes, 0, (int)length);
            return Task.FromResult<string?>(Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            SecKeychainItemFreeContent(IntPtr.Zero, password);
            if (item != IntPtr.Zero) SecKeychainItemFree(item);
        }
    }

    public Task DeleteAsync(string account, CancellationToken cancellationToken = default)
    {
        var found = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)Bytes("SSReceipts").Length, Bytes("SSReceipts"), (uint)Bytes(account).Length, Bytes(account), out _, out var password, out var item);
        if (found != 0) return Task.CompletedTask;
        try { SecKeychainItemDelete(item); }
        finally
        {
            SecKeychainItemFreeContent(IntPtr.Zero, password);
            SecKeychainItemFree(item);
        }
        return Task.CompletedTask;
    }

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceLength, byte[] service, uint accountLength, byte[] account, uint passwordLength, byte[] password, IntPtr item);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychain, uint serviceLength, byte[] service, uint accountLength, byte[] account, out uint passwordLength, out IntPtr passwordData, out IntPtr item);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemModifyAttributesAndData(IntPtr item, IntPtr attributes, uint passwordLength, byte[] password);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemDelete(IntPtr item);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemFree(IntPtr item);
}

public sealed class LinuxSecretStore : ISecretStore
{
    private readonly string _directory;
    private readonly bool _secretTool;

    public LinuxSecretStore(string? directory = null)
    {
        _directory = directory ?? Path.Combine(SSReceipts.Core.Data.AppPaths.DataDirectory, "secrets");
        _secretTool = HasSecretTool();
    }

    public string Kind => _secretTool ? "linux-secret-service" : "linux-private-file";

    public async Task SetAsync(string account, string secret, CancellationToken cancellationToken = default)
    {
        if (_secretTool && await TrySecretToolStore(account, secret, cancellationToken).ConfigureAwait(false)) return;
        Directory.CreateDirectory(_directory);
        var path = FilePath(account);
        await File.WriteAllTextAsync(path, secret, cancellationToken).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public async Task<string?> GetAsync(string account, CancellationToken cancellationToken = default)
    {
        if (_secretTool)
        {
            var fromService = await TrySecretToolLookup(account, cancellationToken).ConfigureAwait(false);
            if (fromService is not null) return fromService;
        }
        var path = FilePath(account);
        return File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false) : null;
    }

    public async Task DeleteAsync(string account, CancellationToken cancellationToken = default)
    {
        if (_secretTool) await TrySecretToolClear(account, cancellationToken).ConfigureAwait(false);
        var path = FilePath(account);
        if (File.Exists(path)) File.Delete(path);
    }

    private string FilePath(string account)
    {
        var safe = new string(account.Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '_').ToArray());
        return Path.Combine(_directory, safe);
    }

    private static bool HasSecretTool()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        return path.Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, "secret-tool")));
    }

    private static async Task<bool> TrySecretToolStore(string account, string secret, CancellationToken cancellationToken)
    {
        try
        {
            var process = Start("store", "--label", "SSReceipts", "service", "SSReceipts", "account", account);
            await process.StandardInput.WriteAsync(secret.AsMemory(), cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string?> TrySecretToolLookup(string account, CancellationToken cancellationToken)
    {
        try
        {
            var process = Start("lookup", "service", "SSReceipts", "account", account);
            var text = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode == 0 ? text : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task TrySecretToolClear(string account, CancellationToken cancellationToken)
    {
        try
        {
            var process = Start("clear", "service", "SSReceipts", "account", account);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The private file delete still runs.
        }
    }

    private static Process Start(params string[] args)
    {
        var start = new ProcessStartInfo("secret-tool")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("secret-tool did not start.");
    }
}
