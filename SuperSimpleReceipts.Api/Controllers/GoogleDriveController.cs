using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Drive.v3;
using SuperSimpleReceipts.Api.Models;
using Microsoft.EntityFrameworkCore;
using System.Collections.Generic;

namespace SuperSimpleReceipts.Api.Controllers
{
    [ApiController]
    [Route("api/google-drive")]
    public class GoogleDriveController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly string _redirectUri;

        public GoogleDriveController(AppDbContext db)
        {
            _db = db;
            // Assuming local dev for now, in prod this would be your actual domain
            _redirectUri = "http://localhost:5270/api/google-drive/callback";
        }

        private async Task<(string clientId, string clientSecret)> GetCredentialsAsync()
        {
            var clientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID") ?? (await _db.AppConfigs.FindAsync("GoogleDrive_ClientId"))?.Value;
            var clientSecret = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET") ?? (await _db.AppConfigs.FindAsync("GoogleDrive_ClientSecret"))?.Value;
            return (clientId ?? "", clientSecret ?? "");
        }

        [HttpGet("authorize")]
        public async Task<IActionResult> Authorize()
        {
            var creds = await GetCredentialsAsync();
            if (string.IsNullOrEmpty(creds.clientId) || string.IsNullOrEmpty(creds.clientSecret))
            {
                return BadRequest("Google Client ID or Secret is missing. Please configure them in Settings.");
            }

            var requestUrl = new GoogleAuthorizationCodeRequestUrl(new Uri("https://accounts.google.com/o/oauth2/v2/auth"))
            {
                ClientId = creds.clientId,
                RedirectUri = _redirectUri,
                Scope = DriveService.Scope.DriveFile,
                AccessType = "offline",
                Prompt = "consent",
                ResponseType = "code"
            };

            return Ok(new { url = requestUrl.Build().ToString() });
        }

        [HttpGet("callback")]
        public async Task<IActionResult> Callback(string code)
        {
            var creds = await GetCredentialsAsync();
            var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
            {
                ClientSecrets = new ClientSecrets
                {
                    ClientId = creds.clientId,
                    ClientSecret = creds.clientSecret
                },
                Scopes = new[] { DriveService.Scope.DriveFile }
            });

            var token = await flow.ExchangeCodeForTokenAsync("user", code, _redirectUri, System.Threading.CancellationToken.None);

            if (token != null && !string.IsNullOrEmpty(token.RefreshToken))
            {
                var config = await _db.AppConfigs.FindAsync("GoogleDrive_RefreshToken");
                if (config != null)
                {
                    config.Value = token.RefreshToken;
                }
                else
                {
                    _db.AppConfigs.Add(new AppConfig { Key = "GoogleDrive_RefreshToken", Value = token.RefreshToken });
                }
                await _db.SaveChangesAsync();

                // Redirect back to frontend settings
                return Redirect("http://localhost:5173/?google_drive=connected");
            }

            return BadRequest("Failed to obtain refresh token. Make sure you haven't already authorized this app or check your Google Console settings (must use 'Offline' access).");
        }

        [HttpGet("status")]
        public async Task<IActionResult> GetStatus()
        {
            var refreshToken = (await _db.AppConfigs.FindAsync("GoogleDrive_RefreshToken"))?.Value;
            var creds = await GetCredentialsAsync();
            return Ok(new { 
                is_connected = !string.IsNullOrEmpty(refreshToken),
                needs_config = string.IsNullOrEmpty(creds.clientId) || string.IsNullOrEmpty(creds.clientSecret),
                client_id = creds.clientId
            });
        }

        [HttpPost("config")]
        public async Task<IActionResult> UpdateConfig([FromBody] dynamic request)
        {
            try {
                string clientId = (string)request.client_id;
                string clientSecret = (string)request.client_secret;

                var cId = await _db.AppConfigs.FindAsync("GoogleDrive_ClientId");
                if (cId != null) cId.Value = clientId;
                else _db.AppConfigs.Add(new AppConfig { Key = "GoogleDrive_ClientId", Value = clientId });

                var cSec = await _db.AppConfigs.FindAsync("GoogleDrive_ClientSecret");
                if (cSec != null) cSec.Value = clientSecret;
                else _db.AppConfigs.Add(new AppConfig { Key = "GoogleDrive_ClientSecret", Value = clientSecret });

                await _db.SaveChangesAsync();
                return Ok();
            } catch (Exception e) {
                return BadRequest(e.Message);
            }
        }

        [HttpDelete("disconnect")]
        public async Task<IActionResult> Disconnect()
        {
            var config = await _db.AppConfigs.FindAsync("GoogleDrive_RefreshToken");
            if (config != null)
            {
                _db.AppConfigs.Remove(config);
                await _db.SaveChangesAsync();
            }
            return Ok();
        }
    }
}
