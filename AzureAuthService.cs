using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public class AzureAuthService
{
    private readonly IConfiguration _config;
    private readonly ILogger<AzureAuthService> _logger;
    private readonly string _tokenCacheFile = @"C:\ServiceTokens\azure_token.json";
    private readonly string[] _scopes = new[] { "https://management.azure.com/.default" };

    public AzureAuthService(IConfiguration config, ILogger<AzureAuthService> logger)
    {
        _config = config;
        _logger = logger;
    }

    public async Task<string> GetAccessTokenAsync(bool forceRefresh = false)
    {
        _logger.LogInformation("🔍 Checking cached token...");

        if (!forceRefresh && TryLoadCachedToken(out var cachedToken))
        {
            if (cachedToken.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
            {
                _logger.LogInformation("✅ Using cached token (expires {ExpiresOn})", cachedToken.ExpiresOn);
                return cachedToken.AccessToken;
            }
            else
            {
                _logger.LogWarning("⚠ Cached token expired — requesting new token...");
            }
        }

        var tenantId = _config["Azure:TenantId"];
        var clientId = _config["Azure:ClientId"];

        _logger.LogInformation("🔐 Starting Device Code Authentication...");
        var options = new DeviceCodeCredentialOptions
        {
            TenantId = tenantId,
            ClientId = clientId,
            AuthorityHost = AzureAuthorityHosts.AzurePublicCloud,
            DeviceCodeCallback = async (code, cancellation) =>
            {
                _logger.LogInformation("➡ Please visit: {Url} and enter code: {Code}", code.VerificationUri, code.UserCode);
                Console.WriteLine($"➡ Please visit: {code.VerificationUri} and enter code: {code.UserCode}");
                await Task.CompletedTask;
            }
        };

        var credential = new DeviceCodeCredential(options);

        try
        {
            _logger.LogInformation("⏳ Requesting new token from Azure...");
            var tokenRequestContext = new TokenRequestContext(_scopes);
            var tokenResult = await credential.GetTokenAsync(tokenRequestContext, CancellationToken.None);

            _logger.LogInformation("✅ Token acquired — expires at {ExpiresOn}", tokenResult.ExpiresOn);

            SaveCachedToken(new CachedToken
            {
                AccessToken = tokenResult.Token,
                ExpiresOn = tokenResult.ExpiresOn
            });

            return tokenResult.Token;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Failed to acquire token");
            throw;
        }
    }

    private bool TryLoadCachedToken(out CachedToken token)
    {
        token = null;

        try
        {
            if (!File.Exists(_tokenCacheFile))
            {
                _logger.LogInformation("ℹ No cached token file found");
                return false;
            }

            var encryptedData = File.ReadAllBytes(_tokenCacheFile);
            var decryptedJson = DecryptData(encryptedData);
            token = JsonSerializer.Deserialize<CachedToken>(decryptedJson);

            _logger.LogInformation("✅ Cached token loaded from file");
            return token != null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "⚠ Failed to load cached token");
            return false;
        }
    }

    private void SaveCachedToken(CachedToken token)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_tokenCacheFile));
            var json = JsonSerializer.Serialize(token, new JsonSerializerOptions { WriteIndented = true });
            var encryptedData = EncryptData(json);
            File.WriteAllBytes(_tokenCacheFile, encryptedData);

            _logger.LogInformation("✅ Token cached to {File}", _tokenCacheFile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Failed to save token to cache");
        }
    }

    private byte[] EncryptData(string plainText)
    {
        byte[] data = Encoding.UTF8.GetBytes(plainText);
        return ProtectedData.Protect(data, null, DataProtectionScope.LocalMachine);
    }

    private string DecryptData(byte[] encryptedData)
    {
        byte[] data = ProtectedData.Unprotect(encryptedData, null, DataProtectionScope.LocalMachine);
        return Encoding.UTF8.GetString(data);
    }

    private class CachedToken
    {
        public string AccessToken { get; set; }
        public DateTimeOffset ExpiresOn { get; set; }
    }
}
