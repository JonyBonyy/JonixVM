using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Client.Managers;

public static class OAuthManager
{
    private const string RedirectUri = "http://127.0.0.1:5055/callback";
    private const string ListenerPrefix = "http://127.0.0.1:5055/callback/";

    private static HttpListener? _activeListener;
    private static CancellationTokenSource? _activeCts;

    public static Task<(bool Success, string Result)> LoginWithGoogleAsync() => LoginAsync("google");
    public static Task<(bool Success, string Result)> LoginWithGitHubAsync() => LoginAsync("github");

    private static async Task<(bool Success, string Result)> LoginAsync(string provider)
    {
        // Cleanly stop any previous unfinished login attempt so port 5055 is never locked
        try { _activeCts?.Cancel(); } catch { }
        try { _activeListener?.Abort(); } catch { }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _activeCts = cts;

        string state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        // 1. Ask the server for the OAuth login URL
        var urlResponse = await SendServerCommandAsync(5, $"{provider}|{state}|{RedirectUri}");
        if (!urlResponse.Success)
            return (false, urlResponse.Result);

        string authUrl = urlResponse.Result;

        // 2. Start local callback listener on port 5055
        using var listener = new HttpListener();
        _activeListener = listener;
        listener.Prefixes.Add(ListenerPrefix);

        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            return (false, $"Port 5055 is busy: {ex.Message}");
        }

        using var _ = cts.Token.Register(() =>
        {
            try { listener.Abort(); } catch { }
        });

        // 3. Open the URL in the user's browser
        try
        {
            OpenBrowser(authUrl);
        }
        catch (Exception ex)
        {
            return (false, $"Could not open browser: {ex.Message}");
        }

        // 4. Wait for Google/GitHub to redirect back to http://127.0.0.1:5055/callback
        try
        {
            var context = await listener.GetContextAsync();
            string? code = context.Request.QueryString["code"];
            string? error = context.Request.QueryString["error"];
            string? returnedState = context.Request.QueryString["state"];

            bool ok = string.IsNullOrWhiteSpace(error)
                      && !string.IsNullOrWhiteSpace(code)
                      && returnedState == state;

            await SendBrowserResponseAsync(context.Response, ok);

            if (!ok)
                return (false, string.IsNullOrWhiteSpace(error) ? "Login was canceled." : $"Provider error: {error}");

            // 5. Send the code to the server to complete login
            return await SendServerCommandAsync(6, $"{provider}|{code}|{RedirectUri}");
        }
        catch (ObjectDisposedException)
        {
            return (false, "Previous login attempt was canceled.");
        }
        catch (HttpListenerException)
        {
            return (false, "Login timed out or was canceled.");
        }
        catch (Exception ex)
        {
            return (false, $"OAuth callback failed: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_activeListener, listener))
                _activeListener = null;
        }
    }

    private static void OpenBrowser(string url)
    {
        if (OperatingSystem.IsLinux())
        {
            var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            psi.ArgumentList.Add(url);
            Process.Start(psi);
        }
        else
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
    }

    private static async Task SendBrowserResponseAsync(HttpListenerResponse response, bool success)
    {
        string html = success
            ? "<html><body style='font-family:sans-serif;text-align:center;margin-top:80px;color:#2A4552'><h2>Login successful!</h2><p>You can close this tab and return to JonixVM.</p></body></html>"
            : "<html><body style='font-family:sans-serif;text-align:center;margin-top:80px;color:#C93B37'><h2>Login canceled or failed.</h2><p>You can close this tab and return to JonixVM.</p></body></html>";

        byte[] buffer = Encoding.UTF8.GetBytes(html);
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = buffer.Length;
        await response.OutputStream.WriteAsync(buffer);
        response.OutputStream.Close();
    }

    private static async Task<(bool Success, string Result)> SendServerCommandAsync(byte opcode, string text)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", 5000);

            byte[] textBytes = Encoding.UTF8.GetBytes(text);
            byte[] payload = new byte[textBytes.Length + 1];
            payload[0] = opcode;
            Array.Copy(textBytes, 0, payload, 1, textBytes.Length);

            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(payload, 0, payload.Length);

            byte[] responseBuffer = new byte[4096];
            int bytesRead = await stream.ReadAsync(responseBuffer, 0, responseBuffer.Length);

            if (bytesRead == 0)
                return (false, "Empty response from server.");

            bool success = responseBuffer[0] == 1;
            string message = bytesRead > 1
                ? Encoding.UTF8.GetString(responseBuffer, 1, bytesRead - 1)
                : (success ? "OK" : "Server rejected the request.");

            return (success, message);
        }
        catch (Exception)
        {
            return (false, "Could not connect to the JonixVM server (port 5000).");
        }
    }
}