using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Server.Managers;

public class QemuManager
{
    private sealed record RunningVmInfo(Process Process, int RamMb, int Cores, string DiskPath);

    private static readonly ConcurrentDictionary<string, RunningVmInfo> RunningVms = new();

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