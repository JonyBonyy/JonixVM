using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Client.Models;

namespace Client.Managers;

public class CloudVmManager : IVmManager
{
    private const string ServerHost = "127.0.0.1";
    private const int ServerPort = 5000;

    public async Task<List<VmConfig>> LoadCloudVmsAsync(string username)
    {
        var vms = new List<VmConfig>();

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
                ms.Position = 0;
                using var reader = new BinaryReader(ms);

                int count = reader.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    vms.Add(new VmConfig
                    {
                        Id = reader.ReadString(),
                        Name = reader.ReadString(),
                        IsoOrImage = reader.ReadString(),
                        IsCloud = reader.ReadBoolean(),
                        IsRunning = reader.ReadBoolean(),
                        DiskPath = reader.ReadString()
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error loading Cloud VMs: {ex.Message}");
        }

        return vms;
    }

    public async Task<bool> SaveCloudVmsAsync(string username, List<VmConfig> cloudVms)
    {
        try
        {
            using var ms = new MemoryStream();
            using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write((byte)4); // Opcode 4 = Save Cloud VMs
                writer.Write(username);
                writer.Write(cloudVms.Count);

                foreach (var vm in cloudVms)
                {
                    writer.Write(vm.Id ?? string.Empty);
                    writer.Write(vm.Name ?? string.Empty);
                    writer.Write(vm.IsoOrImage ?? string.Empty);
                    writer.Write(vm.IsCloud);
                    writer.Write(vm.IsRunning);
                    writer.Write(vm.DiskPath ?? string.Empty);
                }
            }

            byte[] payload = ms.ToArray();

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

    public Task<(bool Success, string Message)> StartCloudVmAsync(string username, string vmName)
    {
        return SendVmCommandAsync(9, username, vmName);
    }

    public Task<(bool Success, string Message)> StopCloudVmAsync(string username, string vmName)
    {
        return SendVmCommandAsync(10, username, vmName);
    }

    private static async Task<(bool Success, string Message)> SendVmCommandAsync(byte opcode, string username, string vmName)
    {
        try
        {
            using var ms = new MemoryStream();
            using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(opcode);
                writer.Write(username);
                writer.Write(vmName);
            }

            byte[] payload = ms.ToArray();

            using var client = new TcpClient();
            await client.ConnectAsync(ServerHost, ServerPort);

            var stream = client.GetStream();
            await stream.WriteAsync(payload, 0, payload.Length);

            using var responseMs = new MemoryStream();
            byte[] buffer = new byte[4096];
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                responseMs.Write(buffer, 0, bytesRead);
            }

            byte[] response = responseMs.ToArray();
            if (response.Length == 0)
                return (false, "Empty response from server.");

            bool success = response[0] == 1;
            string message = response.Length > 1
                ? Encoding.UTF8.GetString(response, 1, response.Length - 1)
                : string.Empty;

            return (success, message);
        }
        catch (Exception ex)
        {
            return (false, $"Connection error: {ex.Message}");
        }
    }
}