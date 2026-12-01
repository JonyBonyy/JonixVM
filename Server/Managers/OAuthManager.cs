using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;

namespace Server.Managers;

public class OAuthManager
{
    // The credentials for Google and GitHub:
    private static readonly string GoogleClientId = Environment.GetEnvironmentVariable("JONIXVM_GOOGLE_ID") ?? "";
    private static readonly string GoogleClientSecret = Environment.GetEnvironmentVariable("JONIXVM_GOOGLE_SECRET") ?? "";

    private static readonly string GitHubClientId = Environment.GetEnvironmentVariable("JONIXVM_GITHUB_ID") ?? "";
    private static readonly string GitHubClientSecret = Environment.GetEnvironmentVariable("JONIXVM_GITHUB_SECRET") ?? "";

    private static readonly HttpClient Http = new();

    public (bool Success, string Result) BuildAuthUrl(string rawPayload)
    {
        string[] parts = rawPayload.Split('|', 3);
        if (parts.Length < 3)
            return (false, "Invalid OAuth URL request.");

        string provider = parts[0].Trim().ToLowerInvariant();
        string state = parts[1].Trim();
        string redirectUri = parts[2].Trim();

        if (provider == "google")
        {
            string id = GoogleClientId.Trim();
            if (string.IsNullOrEmpty(id) || id.StartsWith("YOUR_"))
                return (false, "GoogleClientId is not set in environment variables.");

            string url =
                $"https://accounts.google.com/o/oauth2/v2/auth" +
                $"?client_id={Uri.EscapeDataString(id)}" +
                $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                $"&response_type=code" +
                $"&scope={Uri.EscapeDataString("openid email profile")}" +
                $"&state={Uri.EscapeDataString(state)}" +
                $"&prompt=select_account";

            return (true, url);
        }

        if (provider == "github")
        {
            string id = GitHubClientId.Trim();
            if (string.IsNullOrEmpty(id) || id.StartsWith("YOUR_"))
                return (false, "GitHubClientId is not set in environment variables.");

            string url =
                $"https://github.com/login/oauth/authorize" +
                $"?client_id={Uri.EscapeDataString(id)}" +
                $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                $"&scope={Uri.EscapeDataString("read:user user:email")}" +
                $"&state={Uri.EscapeDataString(state)}";

            return (true, url);
        }

        return (false, $"Unknown OAuth provider: {provider}");
    }

    public async Task<(bool Success, string Result)> ExchangeCodeAsync(string rawPayload)
    {
        string[] parts = rawPayload.Split('|', 3);
        if (parts.Length < 3)
            return (false, "Invalid OAuth callback payload.");

        string provider = parts[0].Trim().ToLowerInvariant();
        string code = parts[1].Trim();
        string redirectUri = parts[2].Trim();

        try
        {
            var userResult = provider switch
            {
                "google" => await GetGoogleUserAsync(code, redirectUri),
                "github" => await GetGitHubUserAsync(code, redirectUri),
                _ => (Success: false, Result: $"Unknown provider: {provider}")
            };

            if (!userResult.Success || string.IsNullOrWhiteSpace(userResult.Result))
                return (false, userResult.Result);

            string email = userResult.Result.Trim().ToLowerInvariant().Replace(":", "_");

            // Ensures the verified OAuth email exists in PostgreSQL (ignored if already registered)
            AccountManager accountManager = new AccountManager();
            await accountManager.RegisterUserAsync(email, $"oauth_{Guid.NewGuid():N}", skipEmailExistenceCheck: true);

            return (true, email);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[OAuth] Server exception: {ex.Message}");
            return (false, $"Server error: {ex.Message}");
        }
    }

    private static async Task<(bool Success, string Result)> GetGoogleUserAsync(string code, string redirectUri)
    {
        string id = GoogleClientId.Trim();
        string secret = GoogleClientSecret.Trim();

        if (string.IsNullOrEmpty(secret) || secret.StartsWith("YOUR_"))
            return (false, "GoogleClientSecret is not set in environment variables.");

        var tokenContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = id,
            ["client_secret"] = secret,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code"
        });

        var tokenRes = await Http.PostAsync("https://oauth2.googleapis.com/token", tokenContent);
        string tokenBody = await tokenRes.Content.ReadAsStringAsync();
        if (!tokenRes.IsSuccessStatusCode)
        {
            Console.WriteLine($"[OAuth] Google token error: {tokenBody}");
            return (false, "Google rejected the login token. Check Client Secret and Redirect URI.");
        }

        using var tokenJson = JsonDocument.Parse(tokenBody);
        if (!tokenJson.RootElement.TryGetProperty("access_token", out var tokenProp))
            return (false, "Google did not return an access token.");

        using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.googleapis.com/oauth2/v2/userinfo");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenProp.GetString());

        var userRes = await Http.SendAsync(req);
        string userBody = await userRes.Content.ReadAsStringAsync();
        if (!userRes.IsSuccessStatusCode)
            return (false, "Failed to read Google profile.");

        using var userJson = JsonDocument.Parse(userBody);
        if (userJson.RootElement.TryGetProperty("email", out var emailProp) && !string.IsNullOrWhiteSpace(emailProp.GetString()))
            return (true, emailProp.GetString()!.Trim().ToLowerInvariant());

        return (false, "Google account did not return an email address.");
    }

    private static async Task<(bool Success, string Result)> GetGitHubUserAsync(string code, string redirectUri)
    {
        string id = GitHubClientId.Trim();
        string secret = GitHubClientSecret.Trim();

        if (string.IsNullOrEmpty(secret) || secret.StartsWith("YOUR_"))
            return (false, "GitHubClientSecret is not set in environment variables.");

        using var tokenReq = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/oauth/access_token");
        tokenReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        tokenReq.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = id,
            ["client_secret"] = secret,
            ["code"] = code,
            ["redirect_uri"] = redirectUri
        });

        var tokenRes = await Http.SendAsync(tokenReq);
        string tokenBody = await tokenRes.Content.ReadAsStringAsync();
        if (!tokenRes.IsSuccessStatusCode)
        {
            Console.WriteLine($"[OAuth] GitHub token error: {tokenBody}");
            return (false, "GitHub rejected the login token. Check Client Secret and Callback URL.");
        }

        using var tokenJson = JsonDocument.Parse(tokenBody);
        if (!tokenJson.RootElement.TryGetProperty("access_token", out var tokenProp))
        {
            Console.WriteLine($"[OAuth] GitHub missing token: {tokenBody}");
            return (false, "GitHub OAuth failed (check Client ID/Secret and Callback URL).");
        }

        string accessToken = tokenProp.GetString()!;

        // 1. Fetch primary email from GitHub's /user/emails endpoint
        using var emailReq = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user/emails");
        emailReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        emailReq.Headers.UserAgent.ParseAdd("JonixVM");

        var emailRes = await Http.SendAsync(emailReq);
        if (emailRes.IsSuccessStatusCode)
        {
            using var emailsJson = JsonDocument.Parse(await emailRes.Content.ReadAsStringAsync());
            string? fallbackEmail = null;

            foreach (var item in emailsJson.RootElement.EnumerateArray())
            {
                string? addr = item.TryGetProperty("email", out var e) ? e.GetString() : null;
                if (string.IsNullOrWhiteSpace(addr)) continue;

                fallbackEmail ??= addr;
                bool isPrimary = item.TryGetProperty("primary", out var p) && p.GetBoolean();
                if (isPrimary)
                    return (true, addr.Trim().ToLowerInvariant());
            }

            if (!string.IsNullOrWhiteSpace(fallbackEmail))
                return (true, fallbackEmail.Trim().ToLowerInvariant());
        }

        // 2. Fallback to public profile email if /user/emails was restricted
        using var userReq = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user");
        userReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        userReq.Headers.UserAgent.ParseAdd("JonixVM");

        var userRes = await Http.SendAsync(userReq);
        if (userRes.IsSuccessStatusCode)
        {
            using var userJson = JsonDocument.Parse(await userRes.Content.ReadAsStringAsync());
            if (userJson.RootElement.TryGetProperty("email", out var emailProp) && !string.IsNullOrWhiteSpace(emailProp.GetString()))
                return (true, emailProp.GetString()!.Trim().ToLowerInvariant());
        }

        return (false, "GitHub account did not return an email address.");
    }
}