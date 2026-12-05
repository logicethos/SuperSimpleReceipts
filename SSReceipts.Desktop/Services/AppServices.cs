using System.Net.Http;
using SSReceipts.Core.Agent;
using SSReceipts.Core.Auth;
using SSReceipts.Core.Banking;
using SSReceipts.Core.Data;
using SSReceipts.Core.Receipts;
using SSReceipts.Core.Reconciliation;
using SSReceipts.Core.Rules;
using SSReceipts.Desktop.Bridge;
using SSReceipts.Desktop.Mcp;

namespace SSReceipts.Desktop.Services;

public sealed class AppServices : IAsyncDisposable
{
    public DesktopSettings Settings { get; private set; }
    public SsReceiptsDatabase Database { get; }
    public RuleStore Rules { get; }
    public BankFeedStore Banks { get; }
    public SwitchingReceiptGateway Receipts { get; }
    public ReconciliationRunner Reconciliation { get; }
    public ApprovalBroker Approvals { get; } = new();
    public AgentToolHost Tools { get; }
    public ISecretStore Secrets { get; }
    public ApiKeyAuthProvider ApiKeys { get; }
    public CursorOAuthAuthProvider OAuth { get; }
    public LocalMcpServer Mcp { get; }
    private IAgentClient? _client;

    public AppServices()
    {
        Settings = DesktopSettings.Load();
        Database = new SsReceiptsDatabase();
        Rules = new RuleStore(Database);
        Banks = new BankFeedStore(Database);
        Receipts = new SwitchingReceiptGateway(new HttpClient(), Settings.ReceiptsApiUrl);
        Reconciliation = new ReconciliationRunner(Rules, new IReconciliationModule[] { new TotalsBalanceModule(), new SupplierMatchModule() });
        Tools = new AgentToolHost(Receipts, Rules, () => Settings.CustomerId);
        Secrets = SecretStoreFactory.Create();
        ApiKeys = new ApiKeyAuthProvider(Secrets);
        OAuth = new CursorOAuthAuthProvider(Secrets, new HttpClient(), () => new OAuthClientSettings(
            Settings.OAuthClientId,
            Environment.GetEnvironmentVariable("SSRECEIPTS_CURSOR_OAUTH_CLIENT_SECRET"),
            Settings.OAuthRedirectUri,
            Settings.OAuthScope));
        Mcp = new LocalMcpServer(Tools, Approvals);
    }

    public async Task InitializeAsync()
    {
        await Database.MigrateAndSeedAsync().ConfigureAwait(false);
        Mcp.Start();
    }

    public async Task<IAgentClient> ClientAsync(CancellationToken cancellationToken = default)
    {
        if (_client is not null) return _client;
        var key = await ApiKeys.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var httpUrl = Settings.AgentBaseUrl;
        if (string.Equals(Settings.Transport, "http", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(httpUrl) && !string.IsNullOrWhiteSpace(key))
        {
            _client = new HttpAgentSdkClient(new HttpClient(), httpUrl, _ => ApiKeys.GetAccessTokenAsync(), Approvals);
            return _client;
        }

        if (string.IsNullOrWhiteSpace(key) || BridgeProcess.LocateBinary() is null)
        {
            _client = new StubAgentClient(Tools, Approvals);
            return _client;
        }

        _client = new BridgeAgentClient(
            _ => ApiKeys.GetAccessTokenAsync(),
            AppPaths.AgentWorkspace,
            Mcp.Url,
            string.IsNullOrWhiteSpace(Settings.ModelId) ? null : Settings.ModelId,
            Path.Combine(AppPaths.DataDirectory, "bridge-agent-id.txt"));
        return _client;
    }

    public async Task ResetClientAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }
    }

    public string ClientModeHint()
    {
        if (string.Equals(Settings.Transport, "http", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(Settings.AgentBaseUrl))
            return "HTTP Agent SDK";
        if (BridgeProcess.LocateBinary() is null)
            return "Stub (bridge binary not installed)";
        return "SDK bridge " + BridgeProcess.PinnedVersion;
    }

    public async ValueTask DisposeAsync()
    {
        await ResetClientAsync().ConfigureAwait(false);
        await Mcp.DisposeAsync().ConfigureAwait(false);
    }
}
