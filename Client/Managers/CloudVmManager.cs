using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Client.Models;

namespace Client.Managers;

public class CloudVmManager : IVmManager
{
    private const string ServerHost = "192.168.1.166";
    private const int ServerPort = 5000;

    private static readonly ConcurrentDictionary<string, Process> ActiveViewers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Raised whenever a VM starts or stops (including when the VNC window is closed or the guest OS shuts down).
    /// Parameters: (vmName, isRunning)
    /// </summary>
    public static event Action<string, bool>? VmRunningStateChanged;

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

    public async Task<(bool Success, string Message)> StopCloudVmAsync(string username, string vmName)
    {
        CloseTrackedViewer(username, vmName);
        var result = await SendVmCommandAsync(10, username, vmName);
        if (result.Success)
            VmRunningStateChanged?.Invoke(vmName, false);

        return result;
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

            // Opcode 9 response format: [1 byte success][4-byte little-endian vncPort][UTF-8 message]
            if (opcode == 9 && response.Length >= 5)
            {
                int vncPort = BinaryPrimitives.ReadInt32LittleEndian(response.AsSpan(1, 4));
                string startMessage = response.Length > 5
                    ? Encoding.UTF8.GetString(response, 5, response.Length - 5)
                    : string.Empty;

                if (success && vncPort > 0)
                {
                    VmRunningStateChanged?.Invoke(vmName, true);
                    var (viewerOk, viewerError) = await LaunchAndTrackVncViewerAsync(username, vmName, ServerHost, vncPort);
                    if (!viewerOk)
                        return (false, $"{startMessage} — {viewerError}");
                }

                return (success, startMessage);
            }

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

    private static async Task<(bool Success, string Error)> LaunchAndTrackVncViewerAsync(
        string username,
        string vmName,
        string host,
        int vncPort)
    {
        string key = BuildViewerKey(username, vmName);

        // Avoid spawning duplicate VNC windows if one is already open for this VM
        if (ActiveViewers.TryGetValue(key, out var existingProc))
        {
            if (!existingProc.HasExited)
                return (true, string.Empty);

            ActiveViewers.TryRemove(key, out _);
            existingProc.Dispose();
        }

        string target = $"{host}:{vncPort}";

        // 1. Try TigerVNC (vncviewer host:port)
        var viewerResult = await TryStartViewerProcessAsync("vncviewer", target);

        // 2. Fallback to virt-viewer (remote-viewer vnc://host:port)
        if (!viewerResult.Found)
            viewerResult = await TryStartViewerProcessAsync("remote-viewer", $"vnc://{target}");

        if (!viewerResult.Found)
            return (false, $"Install 'tigervnc' (vncviewer) or 'virt-viewer' on this PC and connect to {target}.");

        if (!viewerResult.Success || viewerResult.Process == null)
            return (false, viewerResult.Error);

        ActiveViewers[key] = viewerResult.Process;
        _ = WatchViewerExitAsync(username, vmName, key, viewerResult.Process);
        return (true, string.Empty);
    }

    private static async Task WatchViewerExitAsync(string username, string vmName, string key, Process proc)
    {
        try
        {
            await proc.WaitForExitAsync();
        }
        catch
        {
            // Ignore process wait errors if already disposed
        }
        finally
        {
            // Only proceed if this exit wasn't already triggered by clicking "Stop VM" in the UI
            if (ActiveViewers.TryRemove(key, out var removedProc))
            {
                removedProc.Dispose();
                await SendVmCommandAsync(10, username, vmName);
                VmRunningStateChanged?.Invoke(vmName, false);
            }
        }
    }

    private static void CloseTrackedViewer(string username, string vmName)
    {
        string key = BuildViewerKey(username, vmName);
        if (!ActiveViewers.TryRemove(key, out var proc))
            return;

        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort cleanup
        }
        finally
        {
            proc.Dispose();
        }
    }

    private static string BuildViewerKey(string username, string vmName)
    {
        return $"{username.Trim().ToLowerInvariant()}:{vmName.Trim()}";
    }

    private static async Task<(bool Found, bool Success, Process? Process, string Error)> TryStartViewerProcessAsync(
        string fileName,
        string argument)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(argument);

            var proc = Process.Start(psi);
            if (proc == null)
                return (true, false, null, $"Failed to start {fileName}.");

            await Task.Delay(400);
            if (proc.HasExited && proc.ExitCode != 0)
            {
                string stderr = await proc.StandardError.ReadToEndAsync();
                proc.Dispose();
                return (true, false, null, $"{fileName} failed for {argument}: {stderr.Trim()}");
            }

            return (true, true, proc, string.Empty);
        }
        catch (Win32Exception)
        {
            return (false, false, null, string.Empty);
        }
        catch (Exception ex)
        {
            return (true, false, null, ex.Message);
        }
    }
}