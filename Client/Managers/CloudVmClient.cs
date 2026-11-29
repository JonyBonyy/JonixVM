using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Client.Models;

namespace Client.Managers;

public class CloudVmClient : IVmManager
{
    private const string ServerHost = "127.0.0.1";
    private const int ServerPort = 5000;

    public async Task<List<VmConfig>> LoadCloudVmsAsync(string username)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(ServerHost, ServerPort);

            byte[] userBytes = Encoding.UTF8.GetBytes(username);
            byte[] payload = new byte[userBytes.Length + 1];
            payload[0] = 3; // Opcode 3 = Load Cloud VMs
            Array.Copy(userBytes, 0, payload, 1, userBytes.Length);

            var stream = client.GetStream();
            await stream.WriteAsync(payload, 0, payload.Length);

            using var ms = new MemoryStream();
            byte[] buffer = new byte[4096];
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                ms.Write(buffer, 0, bytesRead);
            }

            if (ms.Length > 0)
            {
                string json = Encoding.UTF8.GetString(ms.ToArray());
                return JsonSerializer.Deserialize<List<VmConfig>>(json) ?? new List<VmConfig>();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error loading Cloud VMs: {ex.Message}");
        }

        return new List<VmConfig>();
    }

    public async Task<bool> SaveCloudVmsAsync(string username, List<VmConfig> cloudVms)
    {
        try
        {
            string data = $"{username}\n{JsonSerializer.Serialize(cloudVms)}";
            byte[] dataBytes = Encoding.UTF8.GetBytes(data);
            byte[] payload = new byte[dataBytes.Length + 1];
            payload[0] = 4; // Opcode 4 = Save Cloud VMs
            Array.Copy(dataBytes, 0, payload, 1, dataBytes.Length);

            using var client = new TcpClient();
            await client.ConnectAsync(ServerHost, ServerPort);

            var stream = client.GetStream();
            await stream.WriteAsync(payload, 0, payload.Length);

            byte[] response = new byte[1];
            int bytesRead = await stream.ReadAsync(response, 0, 1);
            return bytesRead > 0 && response[0] == 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error saving Cloud VMs: {ex.Message}");
            return false;
        }
    }
}