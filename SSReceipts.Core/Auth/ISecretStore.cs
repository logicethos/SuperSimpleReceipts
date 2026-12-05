namespace SSReceipts.Core.Auth;

public interface ISecretStore
{
    string Kind { get; }
    Task SetAsync(string account, string secret, CancellationToken cancellationToken = default);
    Task<string?> GetAsync(string account, CancellationToken cancellationToken = default);
    Task DeleteAsync(string account, CancellationToken cancellationToken = default);
}

public sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public string Kind => "memory";

    public Task SetAsync(string account, string secret, CancellationToken cancellationToken = default)
    {
        _values[account] = secret;
        return Task.CompletedTask;
    }

    public Task<string?> GetAsync(string account, CancellationToken cancellationToken = default)
        => Task.FromResult(_values.TryGetValue(account, out var value) ? value : null);

    public Task DeleteAsync(string account, CancellationToken cancellationToken = default)
    {
        _values.Remove(account);
        return Task.CompletedTask;
    }
}

public static class SecretStoreFactory
{
    public static ISecretStore Create()
    {
        if (OperatingSystem.IsWindows()) return new WindowsCredentialStore();
        if (OperatingSystem.IsMacOS()) return new MacKeychainStore();
        return new LinuxSecretStore();
    }
}
