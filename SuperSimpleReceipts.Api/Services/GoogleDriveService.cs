using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Microsoft.EntityFrameworkCore;
using SuperSimpleReceipts.Api.Models;

namespace SuperSimpleReceipts.Api.Services
{
    public class GoogleDriveService
    {
        private readonly AppDbContext _db;
        private readonly string _clientId;
        private readonly string _clientSecret;

        public GoogleDriveService(AppDbContext db)
        {
            _db = db;
            _clientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID") ?? "";
            _clientSecret = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET") ?? "";
        }

        public async Task<DriveService> GetDriveServiceAsync()
        {
            var refreshToken = (await _db.AppConfigs.FindAsync("GoogleDrive_RefreshToken"))?.Value;
            var clientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID") ?? (await _db.AppConfigs.FindAsync("GoogleDrive_ClientId"))?.Value;
            var clientSecret = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET") ?? (await _db.AppConfigs.FindAsync("GoogleDrive_ClientSecret"))?.Value;

            if (string.IsNullOrEmpty(refreshToken))
            {
                throw new Exception("Google Drive not authorized. Please connect in Settings.");
            }

            if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
            {
                throw new Exception("Google Drive credentials missing. Please configure in Settings.");
            }

            var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
            {
                ClientSecrets = new ClientSecrets
                {
                    ClientId = clientId,
                    ClientSecret = clientSecret
                },
                Scopes = new[] { DriveService.Scope.DriveFile }
            });

            var tokenResponse = new TokenResponse { RefreshToken = refreshToken };
            var credential = new UserCredential(flow, "user", tokenResponse);

            return new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = credential,
                ApplicationName = "Super Simple Receipts"
            });
        }

        public async Task<string> GetOrCreateFolderAsync(DriveService service, string folderName, string? parentId = null)
        {
            var query = $"name = '{folderName}' and mimeType = 'application/vnd.google-apps.folder' and trashed = false";
            if (parentId != null) query += $" and '{parentId}' in parents";

            var request = service.Files.List();
            request.Q = query;
            request.Fields = "files(id, name)";
            var result = await request.ExecuteAsync();

            var folder = result.Files.FirstOrDefault();
            if (folder != null) return folder.Id;

            var newFolder = new Google.Apis.Drive.v3.Data.File
            {
                Name = folderName,
                MimeType = "application/vnd.google-apps.folder",
                Parents = parentId != null ? new List<string> { parentId } : null
            };

            var createRequest = service.Files.Create(newFolder);
            createRequest.Fields = "id";
            var createdFolder = await createRequest.ExecuteAsync();
            return createdFolder.Id;
        }

        public async Task<string> UploadFileAsync(byte[] fileBytes, string filename, string mimeType, DateTime? invoiceDate = null)
        {
            var service = await GetDriveServiceAsync();
            var targetDate = invoiceDate ?? DateTime.Now;
            
            // 1. Get or Create "SS Receipts" root
            var rootId = await GetOrCreateFolderAsync(service, "SS Receipts");
            
            // 2. Get or Create Year folder
            var year = targetDate.Year.ToString();
            var yearId = await GetOrCreateFolderAsync(service, year, rootId);
            
            // 3. Get or Create Month folder
            var month = targetDate.ToString("MM - MMMM");
            var monthId = await GetOrCreateFolderAsync(service, month, yearId);

            // 4. Upload File
            var fileMetadata = new Google.Apis.Drive.v3.Data.File
            {
                Name = filename,
                Parents = new List<string> { monthId }
            };

            using (var stream = new MemoryStream(fileBytes))
            {
                var uploadRequest = service.Files.Create(fileMetadata, stream, mimeType);
                uploadRequest.Fields = "id";
                var uploadProgress = await uploadRequest.UploadAsync();
                
                if (uploadProgress.Status == Google.Apis.Upload.UploadStatus.Failed)
                {
                    throw new Exception($"Google Drive upload failed: {uploadProgress.Exception.Message}");
                }

                return uploadRequest.ResponseBody.Id;
            }
        }
    }
}
