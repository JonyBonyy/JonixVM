using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading.Tasks;
using Server.Models;

namespace Server.Managers;

public class QemuManager
{
    private sealed record AllocatedVmInfo(int RamMb, int Cores, int VncPort);

    private static readonly ConcurrentDictionary<string, AllocatedVmInfo> ActiveAllocations = new();

    private const string LibvirtUri = "qemu:///system";
    private const int HostReservedRamMb = 4096;
    private const int HostReservedCores = 2;
    private const int MinVmRamMb = 2048;
    private const int MaxVmRamMb = 4096;
    private const long MinFreeHostDiskBytes = 5L * 1024 * 1024 * 1024; // 5 GB

    private readonly string _homeDir;
    private readonly string _rootDir;
    private readonly string _baseImagesDir;
    private readonly string _instancesDir;

    public QemuManager()
    {
        _homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _rootDir = Path.Combine(_homeDir, "jonixvm-cloud");

        _baseImagesDir = Path.Combine(_rootDir, "base");
        _instancesDir = Path.Combine(_rootDir, "instances");

        Directory.CreateDirectory(_baseImagesDir);
        Directory.CreateDirectory(_instancesDir);
        EnsureLibvirtPermissions();
    }

    public static bool IsKvmAvailable()
    {
        return OperatingSystem.IsLinux() && File.Exists("/dev/kvm");
    }

    public bool IsVmRunning(string email, string vmName)
    {
        string domainName = BuildDomainName(email, vmName);
        var (code, stdout, _) = RunVirsh("--connect", LibvirtUri, "domstate", domainName);
        bool running = code == 0 && stdout.Trim().Equals("running", StringComparison.OrdinalIgnoreCase);

        if (!running)
            ActiveAllocations.TryRemove(domainName, out _);

        return running;
    }

    public string GetInstanceDiskPath(string email, string vmName)
    {
        string safeEmail = SanitizeFileName(email.ToLowerInvariant());
        string safeVm = SanitizeFileName(vmName);
        return Path.Combine(_instancesDir, $"{safeEmail}__{safeVm}.qcow2");
    }

    public async Task<(bool Success, string Message, int VncPort)> StartCloudVmAsync(string email, VmConfig vm)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(vm.Name))
            return (false, "Missing user email or VM name.", 0);

        if (!IsKvmAvailable())
            return (false, "KVM is not available (/dev/kvm was not found on the server).", 0);

        string domainName = BuildDomainName(email, vm.Name);

        if (IsVmRunning(email, vm.Name))
        {
            int existingPort = await GetVncPortAsync(domainName);
            Console.WriteLine($"[QemuManager] {domainName} already running on VNC :{existingPort}");
            return (true, $"\"{vm.Name}\" is already running.", existingPort);
        }

        if (!TryAllocateResources(out int allocatedRamMb, out int allocatedCores, out string capacityError))
            return (false, capacityError, 0);

        var (diskOk, diskOrError) = await EnsureInstanceDiskAsync(email, vm);
        if (!diskOk)
            return (false, diskOrError, 0);

        EnsureLibvirtPermissions(diskOrError);

        string xmlPath = Path.Combine(Path.GetTempPath(), $"{domainName}.xml");

        try
        {
            string xml = BuildDomainXml(domainName, diskOrError, allocatedRamMb, allocatedCores, vm.IsoOrImage);
            await File.WriteAllTextAsync(xmlPath, xml);

            // Remove any leftover inactive domain definition (handles both UEFI NVRAM and BIOS domains)
            await RunVirshAsync("--connect", LibvirtUri, "undefine", domainName, "--nvram");
            await RunVirshAsync("--connect", LibvirtUri, "undefine", domainName);

            var (defineCode, _, defineErr) = await RunVirshAsync("--connect", LibvirtUri, "define", xmlPath);
            if (defineCode != 0)
            {
                Console.WriteLine($"[QemuManager] virsh define failed for {domainName}: {defineErr.Trim()}");
                return (false, $"virsh define failed: {defineErr.Trim()}", 0);
            }

            var (startCode, _, startErr) = await RunVirshAsync("--connect", LibvirtUri, "start", domainName);
            if (startCode != 0)
            {
                await RunVirshAsync("--connect", LibvirtUri, "undefine", domainName, "--nvram");
                await RunVirshAsync("--connect", LibvirtUri, "undefine", domainName);
                Console.WriteLine($"[QemuManager] virsh start failed for {domainName}: {startErr.Trim()}");
                return (false, $"virsh start failed: {startErr.Trim()}", 0);
            }

            int vncPort = await GetVncPortAsync(domainName);
            if (vncPort <= 0)
            {
                Console.WriteLine($"[QemuManager] Started {domainName}, but domdisplay returned no VNC port.");
                return (false, "VM started, but could not determine VNC display port.", 0);
            }

            ActiveAllocations[domainName] = new AllocatedVmInfo(allocatedRamMb, allocatedCores, vncPort);
            Console.WriteLine($"[QemuManager] Started {domainName} via libvirt ({allocatedRamMb} MB RAM, {allocatedCores} cores, VNC :{vncPort})");
            return (true, $"Started \"{vm.Name}\" ({allocatedRamMb / 1024} GB RAM, {allocatedCores} cores).", vncPort);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[QemuManager] Exception starting {domainName}: {ex}");
            return (false, $"Could not launch libvirt VM: {ex.Message}", 0);
        }
        finally
        {
            if (File.Exists(xmlPath))
                File.Delete(xmlPath);
        }
    }

    public (bool Success, string Message) StopCloudVm(string email, string vmName)
    {
        string domainName = BuildDomainName(email, vmName);
        ActiveAllocations.TryRemove(domainName, out _);

        if (!IsVmRunning(email, vmName))
            return (true, $"\"{vmName}\" is already stopped.");

        var (code, _, err) = RunVirsh("--connect", LibvirtUri, "destroy", domainName);
        if (code != 0)
            return (false, $"Failed to stop \"{vmName}\": {err.Trim()}");

        Console.WriteLine($"[QemuManager] Stopped {domainName}");
        return (true, $"Stopped \"{vmName}\".");
    }

    public void StopAllVms()
    {
        foreach (string domainName in ActiveAllocations.Keys.ToList())
        {
            ActiveAllocations.TryRemove(domainName, out _);
            RunVirsh("--connect", LibvirtUri, "destroy", domainName);
        }
    }

    public async Task<(bool Success, string PathOrError)> EnsureInstanceDiskAsync(string email, VmConfig vm)
    {
        string instancePath = GetInstanceDiskPath(email, vm.Name);
        if (File.Exists(instancePath))
        {
            EnsureLibvirtPermissions(instancePath);
            return (true, instancePath);
        }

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

        EnsureLibvirtPermissions();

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

            EnsureLibvirtPermissions(instancePath);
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

        string domainName = BuildDomainName(email, vmName);
        RunVirsh("--connect", LibvirtUri, "undefine", domainName, "--nvram");
        RunVirsh("--connect", LibvirtUri, "undefine", domainName);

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

        string oldDomain = BuildDomainName(email, oldVmName);
        RunVirsh("--connect", LibvirtUri, "undefine", oldDomain, "--nvram");
        RunVirsh("--connect", LibvirtUri, "undefine", oldDomain);

        string oldPath = GetInstanceDiskPath(email, oldVmName);
        string newPath = GetInstanceDiskPath(email, newVmName);

        if (!File.Exists(oldPath) || File.Exists(newPath))
            return;

        try
        {
            File.Move(oldPath, newPath);
            EnsureLibvirtPermissions(newPath);
            Console.WriteLine($"[QemuManager] Renamed disk: {oldPath} -> {newPath}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[QemuManager] Failed to rename disk {oldPath}: {ex.Message}");
        }
    }

    private void EnsureLibvirtPermissions(string? overlayPath = null)
    {
        if (!OperatingSystem.IsLinux())
            return;

        try
        {
            foreach (string dir in new[] { _homeDir, _rootDir, _baseImagesDir, _instancesDir })
            {
                if (Directory.Exists(dir))
                {
                    var mode = File.GetUnixFileMode(dir);
                    File.SetUnixFileMode(dir, mode | UnixFileMode.OtherExecute);
                }
            }

            if (Directory.Exists(_baseImagesDir))
            {
                foreach (string baseFile in Directory.GetFiles(_baseImagesDir, "*.qcow2"))
                {
                    var mode = File.GetUnixFileMode(baseFile);
                    File.SetUnixFileMode(baseFile, mode | UnixFileMode.OtherRead);
                }
            }

            if (!string.IsNullOrWhiteSpace(overlayPath) && File.Exists(overlayPath))
            {
                var mode = File.GetUnixFileMode(overlayPath);
                File.SetUnixFileMode(overlayPath, mode | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[QemuManager] Warning updating libvirt permissions: {ex.Message}");
        }
    }

    private static async Task<int> GetVncPortAsync(string domainName)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            var (code, stdout, _) = await RunVirshAsync("--connect", LibvirtUri, "domdisplay", domainName);
            if (code == 0)
            {
                // virsh domdisplay prints e.g. "vnc://0.0.0.0:0" (display offset) or "vnc://0.0.0.0:5900"
                string displayUri = stdout.Trim();
                int colonIndex = displayUri.LastIndexOf(':');
                if (colonIndex != -1 && int.TryParse(displayUri[(colonIndex + 1)..], out int rawDisplay))
                {
                    int vncPort = rawDisplay < 5900 ? 5900 + rawDisplay : rawDisplay;
                    if (vncPort >= 5900)
                        return vncPort;
                }
            }

            await Task.Delay(150);
        }

        return 0;
    }

    private static string BuildDomainXml(string domainName, string overlayPath, int ramMb, int cpuCores, string osName)
    {
        string escapedName = SecurityElement.Escape(domainName);
        string escapedDisk = SecurityElement.Escape(overlayPath);

        if (IsWindowsOs(osName))
        {
            return $"""
                <domain type='kvm'>
                  <name>{escapedName}</name>
                  <memory unit='MiB'>{ramMb}</memory>
                  <vcpu placement='static'>{cpuCores}</vcpu>
                  <os firmware='efi'>
                    <type arch='x86_64' machine='q35'>hvm</type>
                    <boot dev='hd'/>
                  </os>
                  <features>
                    <acpi/>
                    <apic/>
                    <smm state='on'/>
                    <hyperv mode='custom'>
                      <relaxed state='on'/>
                      <vapic state='on'/>
                      <spinlocks state='on' retries='8191'/>
                    </hyperv>
                  </features>
                  <cpu mode='host-passthrough'/>
                  <clock offset='localtime'>
                    <timer name='rtc' tickpolicy='catchup'/>
                    <timer name='pit' tickpolicy='delay'/>
                    <timer name='hpet' present='no'/>
                    <timer name='hypervclock' present='yes'/>
                  </clock>
                  <devices>
                    <emulator>/usr/bin/qemu-system-x86_64</emulator>
                    <disk type='file' device='disk'>
                      <driver name='qemu' type='qcow2'/>
                      <source file='{escapedDisk}'/>
                      <target dev='vda' bus='virtio'/>
                    </disk>
                    <interface type='network'>
                      <source network='default'/>
                      <model type='virtio'/>
                    </interface>
                    <input type='tablet' bus='usb'/>
                    <tpm model='tpm-crb'>
                      <backend type='emulator' version='2.0'/>
                    </tpm>
                    <graphics type='vnc' port='-1' autoport='yes' listen='0.0.0.0'/>
                    <video>
                      <model type='virtio' heads='1'/>
                    </video>
                  </devices>
                </domain>
                """;
        }

        return $"""
            <domain type='kvm'>
              <name>{escapedName}</name>
              <memory unit='MiB'>{ramMb}</memory>
              <vcpu placement='static'>{cpuCores}</vcpu>
              <os>
                <type arch='x86_64' machine='q35'>hvm</type>
                <boot dev='hd'/>
              </os>
              <features>
                <acpi/>
                <apic/>
              </features>
              <cpu mode='host-passthrough'/>
              <devices>
                <emulator>/usr/bin/qemu-system-x86_64</emulator>
                <disk type='file' device='disk'>
                  <driver name='qemu' type='qcow2'/>
                  <source file='{escapedDisk}'/>
                  <target dev='vda' bus='virtio'/>
                </disk>
                <interface type='network'>
                  <source network='default'/>
                  <model type='virtio'/>
                </interface>
                <input type='tablet' bus='usb'/>
                <graphics type='vnc' port='-1' autoport='yes' listen='0.0.0.0'/>
                <video>
                  <model type='virtio' heads='1'/>
                </video>
              </devices>
            </domain>
            """;
    }

    private static bool IsWindowsOs(string? osName)
    {
        return !string.IsNullOrWhiteSpace(osName) &&
               osName.Trim().Contains("windows", StringComparison.OrdinalIgnoreCase);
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

        foreach (string domainName in ActiveAllocations.Keys.ToList())
        {
            var (code, stdout, _) = RunVirsh("--connect", LibvirtUri, "domstate", domainName);
            if (code != 0 || !stdout.Trim().Equals("running", StringComparison.OrdinalIgnoreCase))
                ActiveAllocations.TryRemove(domainName, out _);
        }

        int totalHostRamMb = GetTotalHostRamMb();
        int usableRamPoolMb = Math.Max(0, totalHostRamMb - HostReservedRamMb);
        int usedRamMb = ActiveAllocations.Values.Sum(v => v.RamMb);
        int freeRamMb = usableRamPoolMb - usedRamMb;

        if (freeRamMb < MinVmRamMb)
        {
            errorMessage = "Not enough free server RAM to start another VM (minimum 2 GB required while keeping 4 GB reserved for the host).";
            return false;
        }

        allocatedRamMb = freeRamMb >= 8192 ? MaxVmRamMb : MinVmRamMb;

        int usableCoresPool = Math.Max(2, Environment.ProcessorCount - HostReservedCores);
        int usedCores = ActiveAllocations.Values.Sum(v => v.Cores);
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

    private static string BuildDomainName(string email, string vmName)
    {
        string safeEmail = SanitizeFileName(email.ToLowerInvariant());
        string safeVm = SanitizeFileName(vmName);
        return $"jonixvm_{safeEmail}__{safeVm}";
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

    private static (int ExitCode, string Stdout, string Stderr) RunVirsh(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "virsh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new Exception("Failed to start virsh.");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return (process.ExitCode, stdout, stderr);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunVirshAsync(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "virsh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new Exception("Failed to start virsh.");
        string stdout = await process.StandardOutput.ReadToEndAsync();
        string stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return (process.ExitCode, stdout, stderr);
    }
}