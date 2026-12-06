using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Server.Models;
using System.Linq;

namespace Server.Managers;

public class QemuManager
{
    private sealed record RunningVmInfo(Process Process, int RamMb, int Cores, string DiskPath);

    private static readonly ConcurrentDictionary<string, RunningVmInfo> RunningVms = new();

    private const int HostReservedRamMb = 4096;
    private const int HostReservedCores = 2;
    private const int MinVmRamMb = 2048;
    private const int MaxVmRamMb = 4096;
    private const long MinFreeHostDiskBytes = 5L * 1024 * 1024 * 1024; // 5 GB
    
    private readonly string _baseImagesDir;
    private readonly string _instancesDir;

    public QemuManager()
    {
        string homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string rootDir = Path.Combine(homeDir, "jonixvm-cloud");

        _baseImagesDir = Path.Combine(rootDir, "base");
        _instancesDir = Path.Combine(rootDir, "instances");

        Directory.CreateDirectory(_baseImagesDir);
        Directory.CreateDirectory(_instancesDir);
    }

    public static bool IsKvmAvailable()
    {
        return OperatingSystem.IsLinux() && File.Exists("/dev/kvm");
    }

    public bool IsVmRunning(string email, string vmName)
    {
        string key = BuildVmKey(email, vmName);
        if (!RunningVms.TryGetValue(key, out var info))
            return false;

        if (info.Process.HasExited)
        {
            RunningVms.TryRemove(key, out _);
            info.Process.Dispose();
            return false;
        }

        return true;
    }

    public string GetInstanceDiskPath(string email, string vmName)
    {
        string safeEmail = SanitizeFileName(email.ToLowerInvariant());
        string safeVm = SanitizeFileName(vmName);
        return Path.Combine(_instancesDir, $"{safeEmail}__{safeVm}.qcow2");
    }
    
    public async Task<(bool Success, string Message)> StartCloudVmAsync(string email, VmConfig vm)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(vm.Name))
            return (false, "Missing user email or VM name.");

        if (!IsKvmAvailable())
            return (false, "KVM is not available (/dev/kvm was not found on the server).");

        string key = BuildVmKey(email, vm.Name);
        if (IsVmRunning(email, vm.Name))
            return (true, $"\"{vm.Name}\" is already running.");

        if (!TryAllocateResources(out int allocatedRamMb, out int allocatedCores, out string capacityError))
            return (false, capacityError);

        var (diskOk, diskOrError) = await EnsureInstanceDiskAsync(email, vm);
        if (!diskOk)
            return (false, diskOrError);

        string safeTitle = vm.Name.Replace("\"", "'");
        string args = $"-enable-kvm -cpu host -m {allocatedRamMb} -smp {allocatedCores} " +
                      $"-drive file=\"{diskOrError}\",format=qcow2 " +
                      $"-vga virtio -display gtk -nic user,model=virtio-net-pci " +
                      $"-name \"JonixVM - {safeTitle}\"";

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "qemu-system-x86_64",
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = false
            };

            var process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

            process.Exited += (_, _) =>
            {
                if (RunningVms.TryRemove(key, out var exitedInfo))
                    exitedInfo.Process.Dispose();

                Console.WriteLine($"[QemuManager] VM stopped: {key}");
            };

            if (!process.Start())
                return (false, "Failed to start qemu-system-x86_64 process.");

            // Wait briefly to catch immediate launch errors (missing binary, bad arguments, permissions)
            await Task.Delay(350);
            if (process.HasExited)
            {
                string stderr = await process.StandardError.ReadToEndAsync();
                process.Dispose();
                return (false, string.IsNullOrWhiteSpace(stderr)
                    ? "QEMU exited immediately after launch."
                    : $"QEMU error: {stderr.Trim()}");
            }

            RunningVms[key] = new RunningVmInfo(process, allocatedRamMb, allocatedCores, diskOrError);
            Console.WriteLine($"[QemuManager] Started {key} (PID {process.Id}, {allocatedRamMb} MB RAM, {allocatedCores} cores)");
            return (true, $"Started \"{vm.Name}\" ({allocatedRamMb / 1024} GB RAM, {allocatedCores} cores).");
        }
        catch (Exception ex)
        {
            return (false, $"Could not launch QEMU: {ex.Message}");
        }
    }

    public (bool Success, string Message) StopCloudVm(string email, string vmName)
    {
        string key = BuildVmKey(email, vmName);

        if (!RunningVms.TryRemove(key, out var info))
            return (true, $"\"{vmName}\" is already stopped.");

        try
        {
            if (!info.Process.HasExited)
                info.Process.Kill(entireProcessTree: true);

            info.Process.Dispose();
            Console.WriteLine($"[QemuManager] Stopped {key}");
            return (true, $"Stopped \"{vmName}\".");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to stop \"{vmName}\": {ex.Message}");
        }
    }

    public void StopAllVms()
    {
        foreach (var key in RunningVms.Keys.ToList())
        {
            if (RunningVms.TryRemove(key, out var info))
            {
                try
                {
                    if (!info.Process.HasExited)
                        info.Process.Kill(entireProcessTree: true);

                    info.Process.Dispose();
                }
                catch
                {
                    // Best-effort cleanup on shutdown
                }
            }
        }
    }
    
    public async Task<(bool Success, string PathOrError)> EnsureInstanceDiskAsync(string email, VmConfig vm)
    {
        string instancePath = GetInstanceDiskPath(email, vm.Name);
        if (File.Exists(instancePath))
            return (true, instancePath);

        try
        {
            var drive = new DriveInfo(_instancesDir);
            if (drive.AvailableFreeSpace < MinFreeHostDiskBytes) 
                return (false, "Server storage is low (less than 5 GB free). Free up disk space before creating a new VM.");
        }
        catch
        { 
            // Ignore drive check failure on virtual filesystems
        }

        string baseImageFile = ResolveBaseImageFilename(vm.IsoOrImage);
        string baseImagePath = Path.Combine(_baseImagesDir, baseImageFile);

        if (!File.Exists(baseImagePath))
        {
            return (false, 
                $"Base image \"{baseImageFile}\" not found. Place a bootable .qcow2 image at: {baseImagePath}");
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "qemu-img",
                Arguments = $"create -f qcow2 -b \"{baseImagePath}\" -F qcow2 \"{instancePath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return (false, "Failed to start qemu-img.");

            await proc.WaitForExitAsync();
            if (proc.ExitCode != 0)
            {
                string err = await proc.StandardError.ReadToEndAsync();
                return (false, $"qemu-img failed: {err.Trim()}");
            }

            return (true, instancePath);
        }
        catch (Exception ex)
        {
            return (false, $"Error creating overlay disk: {ex.Message}");
        }
    }

    public void DeleteInstanceDisk(string email, string vmName)
    {
        StopCloudVm(email, vmName);

        string instancePath = GetInstanceDiskPath(email, vmName);
        if (!File.Exists(instancePath))
            return;
        try
        {
            File.Delete(instancePath);
            Console.WriteLine($"[QemuManager] Deleted disk: {instancePath}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[QemuManager] Failed to delete disk {instancePath}: {ex.Message}");
        }
    }

    public void RenameInstanceDisk(string email, string oldVmName, string newVmName)
    {
        if (string.Equals(oldVmName, newVmName, StringComparison.Ordinal))
            return;

        StopCloudVm(email, oldVmName);

        string oldPath = GetInstanceDiskPath(email, oldVmName);
        string newPath = GetInstanceDiskPath(email, newVmName);
        
        if (!File.Exists(oldPath) || File.Exists(newPath))
            return;

        try
        {
            File.Move(oldPath, newPath);
            Console.WriteLine($"[QemuManager] Renamed disk: {oldPath} -> {newPath}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[QemuManager] Failed to rename disk {oldPath}: {ex.Message}");
        }
    }

    private static string ResolveBaseImageFilename(string osName)
    {
        return osName.Trim().ToLowerInvariant() switch
        {
            "ubuntu" => "ubuntu.qcow2",
            "arch linux" or "arch" => "arch.qcow2",
            "fedora" => "fedora.qcow2",
            "windows 11" or "windows11" => "windows11.qcow2",
            _ => $"{SanitizeFileName(osName.ToLowerInvariant())}.qcow2"
        };
    }
    
    private bool TryAllocateResources(out int allocatedRamMb, out int allocatedCores, out string errorMessage)
    {
        allocatedRamMb = 0;
        allocatedCores = 0;
        errorMessage = string.Empty;

        // Clean up any stale entries that exited unexpectedly before calculating free capacity
        foreach (var kvp in RunningVms)
        {
            if (kvp.Value.Process.HasExited && RunningVms.TryRemove(kvp.Key, out var dead))
                dead.Process.Dispose();
        }

        int totalHostRamMb = GetTotalHostRamMb();
        int usableRamPoolMb = Math.Max(0, totalHostRamMb - HostReservedRamMb);
        int usedRamMb = RunningVms.Values.Sum(v => v.RamMb);
        int freeRamMb = usableRamPoolMb - usedRamMb;

        if (freeRamMb < MinVmRamMb)
        {
            errorMessage = "Not enough free server RAM to start another VM (minimum 2 GB required while keeping 4 GB reserved for the host).";
            return false;
        }

        // Give 4 GB when at least 8 GB remains in the pool, otherwise scale down to 2 GB
        allocatedRamMb = freeRamMb >= 8192 ? MaxVmRamMb : MinVmRamMb;

        int usableCoresPool = Math.Max(2, Environment.ProcessorCount - HostReservedCores);
        int usedCores = RunningVms.Values.Sum(v => v.Cores);
        int freeCores = Math.Max(2, usableCoresPool - usedCores);

        allocatedCores = freeCores >= 6 ? 4 : 2;
        return true;
    }

    private static int GetTotalHostRamMb()
    {
        try
        {
            if (File.Exists("/proc/meminfo"))
            {
                foreach (string line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                    {
                        string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && long.TryParse(parts[1], out long kb))
                            return (int)(kb / 1024);
                    }
                }
            }
        }
        catch
        {
            // Fall through to default
        }

        return 16384; // 16 GB fallback
    }

    private static string BuildVmKey(string email, string vmName)
    {
        return $"{email.Trim().ToLowerInvariant()}:{vmName.Trim()}";
    }

    private static string SanitizeFileName(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char c in input.Trim())
        {
            sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "vm";
    }
}