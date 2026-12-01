using System;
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

        // 1. Initialize and test the database connection
        DatabaseManager dbManager = new DatabaseManager();
        bool isDbConnected = await dbManager.TestConnectionAsync();

        if (!isDbConnected)
        {
            Console.WriteLine("Fatal Error: Shutting down server because database is unreachable.");
            return;
        }

        // Make sure the cloud_vms table exists in PostgreSQL
        CloudVmManager cloudVmManager = new CloudVmManager();
        await cloudVmManager.EnsureTableExistsAsync();

        OAuthManager oauthManager = new OAuthManager();

        // 2. Start the TCP Listener on port 5000
        TcpListener listener = new TcpListener(IPAddress.Any, 5000);
        listener.Start();
        Console.WriteLine("Server is actively listening on port 5000 (Open to local network)...");

        // 3. Keep the server awake to accept incoming connections
        while (true)
        {
            TcpClient client = await listener.AcceptTcpClientAsync();

            try
            {
                if (client.Client.RemoteEndPoint != null)
                {
                    Console.WriteLine($"[+] New client connected from IP & Port: {client.Client.RemoteEndPoint}");
                }

                NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[65536];

                int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length);

                if (bytesRead > 0)
                {
                    byte commandType = buffer[0];
                    Console.WriteLine($"Received binary data! Command ID: {commandType}, Total Bytes: {bytesRead}");

                    // Opcode 1 = Log In
                    if (commandType == 1)
                    {
                        string credentials = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                        string[] parts = credentials.Split(':');

                        if (parts.Length == 2)
                        {
                            string username = parts[0];
                            string password = parts[1];

                            AccountManager accountManager = new AccountManager();
                            bool isValid = await accountManager.LoginUserAsync(username, password);

                            if (isValid)
                            {
                                Console.WriteLine($"Login Success! User '{username}' is now connected.");
                                await stream.WriteAsync(new byte[] { 1 }, 0, 1);
                            }
                            else
                            {
                                Console.WriteLine($"Login Failed! Incorrect username or password for '{username}'.");
                                await stream.WriteAsync(new byte[] { 0 }, 0, 1);
                            }
                        }
                    }
                    // Opcode 2 = Sign Up / Register
                    else if (commandType == 2)
                    {
                        string credentials = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                        string[] parts = credentials.Split(':');

                        if (parts.Length == 2)
                        {
                            string username = parts[0];
                            string password = parts[1];

                            AccountManager accountManager = new AccountManager();
                            bool success = await accountManager.RegisterUserAsync(username, password);

                            if (success)
                            {
                                Console.WriteLine($"Success! User '{username}' has been saved to the database.");
                                await stream.WriteAsync(new byte[] { 1 }, 0, 1);
                            }
                            else
                            {
                                await stream.WriteAsync(new byte[] { 0 }, 0, 1);
                            }
                        }
                    }
                    // Opcode 3 = Load User's Cloud VMs
                    else if (commandType == 3)
                    {
                        string username = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                        string json = await cloudVmManager.GetCloudVmsJsonAsync(username);
                        byte[] responseBytes = Encoding.UTF8.GetBytes(json);
                        await stream.WriteAsync(responseBytes, 0, responseBytes.Length);
                        Console.WriteLine($"Sent Cloud VMs for user '{username}'.");
                    }
                    // Opcode 4 = Save User's Cloud VMs
                    else if (commandType == 4)
                    {
                        string data = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                        int splitIndex = data.IndexOf('\n');

                        if (splitIndex > 0)
                        {
                            string username = data.Substring(0, splitIndex);
                            string json = data.Substring(splitIndex + 1);

                            bool saved = await cloudVmManager.SaveCloudVmsJsonAsync(username, json);
                            await stream.WriteAsync(new byte[] { saved ? (byte)1 : (byte)0 }, 0, 1);
                            Console.WriteLine($"Saved Cloud VMs for user '{username}': {saved}");
                        }
                    }
                    // Opcode 5 = Build OAuth Authorize URL
                    else if (commandType == 5)
                    {
                        string request = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                        var (ok, result) = oauthManager.BuildAuthUrl(request);
                        await SendStatusStringAsync(stream, ok, result);
                    }
                    // Opcode 6 = Complete OAuth Login (Exchange Code)
                    else if (commandType == 6)
                    {
                        string request = Encoding.UTF8.GetString(buffer, 1, bytesRead - 1);
                        var (ok, result) = await oauthManager.ExchangeCodeAsync(request);
                        Console.WriteLine($"OAuth login result: {(ok ? $"Success ({result})" : $"Failed ({result})")}");
                        await SendStatusStringAsync(stream, ok, result);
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
    }

    private static async Task SendStatusStringAsync(NetworkStream stream, bool success, string text)
    {
        byte[] textBytes = Encoding.UTF8.GetBytes(text);
        byte[] response = new byte[textBytes.Length + 1];
        response[0] = success ? (byte)1 : (byte)0;
        Array.Copy(textBytes, 0, response, 1, textBytes.Length);
        await stream.WriteAsync(response, 0, response.Length);
    }
}