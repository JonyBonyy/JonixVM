using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Server.Managers;

namespace Server;

class Program
{
    static async Task Main(string[] args)
    {
        Console.WriteLine("Starting Server");

        DatabaseManager dbManager = new DatabaseManager();
        bool isDbConnected = await dbManager.TestConnectionAsync();

        if (!isDbConnected)
        {
            Console.WriteLine("Fatal Error: Shutting down server because database is unreachable.");
            return;
        }

        CloudVmManager cloudVmManager = new CloudVmManager();
        await cloudVmManager.EnsureTableExistsAsync();

        AccountManager accountManager = new AccountManager();
        OAuthManager oauthManager = new OAuthManager();

        TcpListener listener = new TcpListener(IPAddress.Any, 5000);
        listener.Start();
        Console.WriteLine("Server is actively listening on port 5000 (Open to local network)...");

        while (true)
        {
            TcpClient client = await listener.AcceptTcpClientAsync();
            _ = HandleClientAsync(client, cloudVmManager, accountManager, oauthManager);
        }
    }

    private static async Task HandleClientAsync(
        TcpClient client,
        CloudVmManager cloudVmManager,
        AccountManager accountManager,
        OAuthManager oauthManager)
    {
        try
        {
            if (client.Client.RemoteEndPoint != null)
            {
                Console.WriteLine($"[+] New client connected from IP & Port: {client.Client.RemoteEndPoint}");
            }

            await using NetworkStream stream = client.GetStream();
            byte[] buffer = new byte[65536];

            int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length);

            if (bytesRead > 0)
            {
                byte commandType = buffer[0];
                Console.WriteLine($"Received binary data! Command ID: {commandType}, Total Bytes: {bytesRead}");

                if (commandType == 1)
                {
                    string credentials = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                    string[] parts = credentials.Split(':', 2);

                    if (parts.Length == 2)
                    {
                        string email = parts[0];
                        string password = parts[1];

                        var (isValid, message) = await accountManager.LoginUserAsync(email, password);
                        Console.WriteLine(isValid
                            ? $"Login Success! User '{email}' is now connected."
                            : $"Login Failed for '{email}': {message}");

                        await SendStatusStringAsync(stream, isValid, message);
                    }
                    else
                    {
                        await SendStatusStringAsync(stream, false, "Invalid login payload.");
                    }
                }
                else if (commandType == 2)
                {
                    string credentials = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                    string[] parts = credentials.Split(':', 2);

                    if (parts.Length == 2)
                    {
                        string email = parts[0];
                        string password = parts[1];

                        var (success, message) = await accountManager.RegisterUserAsync(email, password);
                        Console.WriteLine(success
                            ? $"Success! User '{email}' has been saved to the database."
                            : $"Registration Failed for '{email}': {message}");

                        await SendStatusStringAsync(stream, success, message);
                    }
                    else
                    {
                        await SendStatusStringAsync(stream, false, "Invalid registration payload.");
                    }
                }
                else if (commandType == 3)
                {
                    string email = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                    byte[] responseBytes = await cloudVmManager.GetCloudVmsBytesAsync(email);
                    await stream.WriteAsync(responseBytes, 0, responseBytes.Length);
                    Console.WriteLine($"Sent Cloud VMs for user '{email}'.");
                }
                else if (commandType == 4)
                {
                    using var ms = new MemoryStream(buffer, 1, bytesRead - 1);
                    using var reader = new BinaryReader(ms);

                    string email = reader.ReadString();
                    byte[] vmBytes = reader.ReadBytes((int)(ms.Length - ms.Position));

                    bool saved = await cloudVmManager.SaveCloudVmsBytesAsync(email, vmBytes);
                    await stream.WriteAsync(new byte[] { saved ? (byte)1 : (byte)0 }, 0, 1);
                    Console.WriteLine($"Saved Cloud VMs for user '{email}': {saved}");
                }
                else if (commandType == 5)
                {
                    string request = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                    var (ok, result) = oauthManager.BuildAuthUrl(request);
                    await SendStatusStringAsync(stream, ok, result);
                }
                else if (commandType == 6)
                {
                    string request = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                    var (ok, result) = await oauthManager.ExchangeCodeAsync(request);
                    Console.WriteLine($"OAuth login result: {(ok ? $"Success ({result})" : $"Failed ({result})")}");
                    await SendStatusStringAsync(stream, ok, result);
                }
                else if (commandType == 7)
                {
                    string email = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                    var (ok, message) = await accountManager.SendPasswordResetCodeAsync(email);
                    await SendStatusStringAsync(stream, ok, message);
                }
                else if (commandType == 8)
                {
                    string request = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                    var (ok, message) = await accountManager.ResetPasswordAsync(request);
                    await SendStatusStringAsync(stream, ok, message);
                }
                else if (commandType == 9)
                {
                    using var ms = new MemoryStream(buffer, 1, bytesRead - 1);
                    using var reader = new BinaryReader(ms);

                    string email = reader.ReadString();
                    string vmName = reader.ReadString();

                    var (ok, message, vncPort) = await cloudVmManager.StartCloudVmAsync(email, vmName);
                    Console.WriteLine($"Start Cloud VM '{vmName}' for '{email}': {ok} (VNC :{vncPort}) ({message})");
                    await SendStartVmResponseAsync(stream, ok, vncPort, message);
                }
                else if (commandType == 10)
                {
                    using var ms = new MemoryStream(buffer, 1, bytesRead - 1);
                    using var reader = new BinaryReader(ms);

                    string email = reader.ReadString();
                    string vmName = reader.ReadString();

                    var (ok, message) = cloudVmManager.StopCloudVm(email, vmName);
                    Console.WriteLine($"Stop Cloud VM '{vmName}' for '{email}': {ok} ({message})");
                    await SendStatusStringAsync(stream, ok, message);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Client error: {ex.Message}");
        }
        finally
        {
            client.Close();
        }
    }

    private static async Task SendStatusStringAsync(NetworkStream stream, bool success, string text)
    {
        byte[] textBytes = Encoding.UTF8.GetBytes(text);
        byte[] response = new byte[textBytes.Length + 1];
        response[0] = success ? (byte)1 : (byte)0;
        Array.Copy(textBytes, 0, response, 1, textBytes.Length);
        await stream.WriteAsync(response, 0, response.Length);
    }

    private static async Task SendStartVmResponseAsync(NetworkStream stream, bool success, int vncPort, string text)
    {
        byte[] textBytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
        byte[] response = new byte[1 + 4 + textBytes.Length];
        response[0] = success ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(1, 4), vncPort);
        Array.Copy(textBytes, 0, response, 5, textBytes.Length);
        await stream.WriteAsync(response, 0, response.Length);
    }
}