using Avalonia.Controls;
using Avalonia.Interactivity;
using SSReceipts.Core.Auth;
using SSReceipts.Desktop.Services;

namespace SSReceipts.Desktop.Views;

public partial class SignInWindow : Window
{
    private readonly AppServices _services;

    public SignInWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();
        TransportBox.Text = services.Settings.Transport;
        AgentUrlBox.Text = services.Settings.AgentBaseUrl;
        ModelBox.Text = services.Settings.ModelId;
        CustomerBox.Text = services.Settings.CustomerId;
        ClientIdBox.Text = services.Settings.OAuthClientId;
        RedirectBox.Text = services.Settings.OAuthRedirectUri;
        Status.Text = "The API key field stays empty. A saved key is not shown again.";
    }

    private async void SaveKey(object? sender, RoutedEventArgs e)
    {
        try
        {
            await _services.ApiKeys.SaveAsync(ApiKeyBox.Text ?? "");
            ApiKeyBox.Text = "";
            var status = await _services.ApiKeys.GetStatusAsync();
            Status.Text = status.Label;
        }
        catch (Exception ex)
        {
            Status.Text = ex.Message;
        }
    }

    private async void SignOut(object? sender, RoutedEventArgs e)
    {
        await _services.ApiKeys.SignOutAsync();
        await _services.OAuth.SignOutAsync();
        Status.Text = "Signed out. Environment variables are unchanged.";
    }

    private void SaveConnection(object? sender, RoutedEventArgs e)
    {
        _services.Settings.Transport = string.IsNullOrWhiteSpace(TransportBox.Text) ? "bridge" : TransportBox.Text.Trim();
        _services.Settings.AgentBaseUrl = AgentUrlBox.Text?.Trim() ?? "";
        _services.Settings.ModelId = ModelBox.Text?.Trim() ?? "";
        _services.Settings.CustomerId = string.IsNullOrWhiteSpace(CustomerBox.Text) ? "local" : CustomerBox.Text.Trim();
        _services.Settings.OAuthClientId = ClientIdBox.Text?.Trim() ?? "";
        _services.Settings.OAuthRedirectUri = RedirectBox.Text?.Trim() ?? "";
        _services.Settings.Save();
        Status.Text = "Connection saved. Secrets were not written to the settings file.";
    }

    private async void OAuth(object? sender, RoutedEventArgs e)
    {
        SaveConnection(sender, e);
        try
        {
            if (!string.IsNullOrWhiteSpace(ClientSecretBox.Text))
                await _services.Secrets.SetAsync(CursorOAuthAuthProvider.SecretAccount, ClientSecretBox.Text.Trim());
            ClientSecretBox.Text = "";
            await _services.OAuth.SignInAsync();
            var status = await _services.OAuth.GetStatusAsync();
            Status.Text = status.Label + " The bridge still uses the API key.";
        }
        catch (Exception ex)
        {
            Status.Text = ex.Message;
        }
    }
}
