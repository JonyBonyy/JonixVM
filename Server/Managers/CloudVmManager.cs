using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Npgsql;
using Server.Models;

namespace Server.Managers;

public class CloudVmManager
{
    private static readonly string ConnString =
    Environment.GetEnvironmentVariable("JONIXVM_DB_CONN")
    ?? throw new InvalidOperationException("JONIXVM_DB_CONN environment variable is not set.");
    private readonly QemuManager _qemuManager = new();

    public async Task EnsureTableExistsAsync()
    {
        try
        {
            await using var conn = new NpgsqlConnection(ConnString);
            await conn.OpenAsync();

            string query = @"
                CREATE TABLE IF NOT EXISTS cloud_vms (
                    id SERIAL PRIMARY KEY,
                    vm_id TEXT NOT NULL,
                    username TEXT NOT NULL,
                    name TEXT NOT NULL,
                    os TEXT NOT NULL
                );";

            await using var cmd = new NpgsqlCommand(query, conn);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Database Error (Create cloud_vms Table): {ex.Message}");
        }
    }

    public async Task<byte[]> GetCloudVmsBytesAsync(string username)
    {
        var vms = new List<VmConfig>();

        try
        {
            await using var conn = new NpgsqlConnection(ConnString);
            await conn.OpenAsync();

            string query = "SELECT vm_id, name, os FROM cloud_vms WHERE username = @username ORDER BY id;";
            await using var cmd = new NpgsqlCommand(query, conn);
            cmd.Parameters.AddWithValue("username", username);

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                string name = reader.GetString(1);
                vms.Add(new VmConfig
                {
                    Id = reader.GetString(0),
                    Name = name,
                    IsoOrImage = reader.GetString(2),
                    IsCloud = true,
                    IsRunning = _qemuManager.IsVmRunning(username, name),
                    DiskPath = _qemuManager.GetInstanceDiskPath(username, name)
                });
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Database Error (Get Cloud VMs): {ex.Message}");
        }

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        writer.Write(vms.Count);
        foreach (var vm in vms)
        {
            writer.Write(vm.Id ?? string.Empty);
            writer.Write(vm.Name ?? string.Empty);
            writer.Write(vm.IsoOrImage ?? string.Empty);
            writer.Write(vm.IsCloud);
            writer.Write(vm.IsRunning);
            writer.Write(vm.DiskPath ?? string.Empty);
        }

        return ms.ToArray();
    }

    public async Task<bool> SaveCloudVmsBytesAsync(string username, byte[] data)
    {
        try
        {
            var vms = new List<VmConfig>();
            if (data.Length > 0)
            {
                using var ms = new MemoryStream(data);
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

            await using var conn = new NpgsqlConnection(ConnString);
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();

            var existingVms = new List<(string Id, string Name, string Os)>();
            await using (var selectCmd = new NpgsqlCommand("SELECT vm_id, name, os FROM cloud_vms WHERE username = @username;", conn, tx))
            {
                selectCmd.Parameters.AddWithValue("username", username);
                await using var reader = await selectCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    existingVms.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
                }
            }

            await using (var deleteCmd = new NpgsqlCommand("DELETE FROM cloud_vms WHERE username = @username;", conn, tx))
            {
                deleteCmd.Parameters.AddWithValue("username", username);
                await deleteCmd.ExecuteNonQueryAsync();
            }

            string insertQuery = "INSERT INTO cloud_vms (vm_id, username, name, os) VALUES (@vmId, @username, @name, @os);";

            foreach (var vm in vms)
            {
                await using var insertCmd = new NpgsqlCommand(insertQuery, conn, tx);
                insertCmd.Parameters.AddWithValue("vmId", string.IsNullOrWhiteSpace(vm.Id) ? Guid.NewGuid().ToString() : vm.Id);
                insertCmd.Parameters.AddWithValue("username", username);
                insertCmd.Parameters.AddWithValue("name", vm.Name);
                insertCmd.Parameters.AddWithValue("os", vm.IsoOrImage);
                await insertCmd.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();

            foreach (var oldVm in existingVms)
            {
                var match = vms.Find(v => !string.IsNullOrWhiteSpace(v.Id) && v.Id == oldVm.Id)
                            ?? vms.Find(v => string.Equals(v.Name, oldVm.Name, StringComparison.Ordinal));

                if (match == null || !string.Equals(oldVm.Os, match.IsoOrImage, StringComparison.OrdinalIgnoreCase))
                {
                    _qemuManager.DeleteInstanceDisk(username, oldVm.Name);
                }
                else if (!string.Equals(oldVm.Name, match.Name, StringComparison.Ordinal))
                {
                    _qemuManager.RenameInstanceDisk(username, oldVm.Name, match.Name);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Database Error (Save Cloud VMs): {ex.Message}");
            return false;
        }
    }

    public async Task<(bool Success, string Message, int VncPort)> StartCloudVmAsync(string email, string vmName)
    {
        var vm = await GetCloudVmByNameAsync(email, vmName);
        if (vm == null)
            return (false, $"Cloud VM \"{vmName}\" was not found.", 0);

        return await _qemuManager.StartCloudVmAsync(email, vm);
    }

    private async Task<VmConfig?> GetCloudVmByNameAsync(string email, string vmName)
    {
        byte[] data = await GetCloudVmsBytesAsync(email);
        if (data.Length == 0)
            return null;

        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms);

        int count = reader.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            var vm = new VmConfig
            {
                Id = reader.ReadString(),
                Name = reader.ReadString(),
                IsoOrImage = reader.ReadString(),
                IsCloud = reader.ReadBoolean(),
                IsRunning = reader.ReadBoolean(),
                DiskPath = reader.ReadString()
            };

            if (string.Equals(vm.Name, vmName, StringComparison.OrdinalIgnoreCase))
                return vm;
        }

        return null;
    }

    public (bool Success, string Message) StopCloudVm(string username, string vmName)
    {
        return _qemuManager.StopCloudVm(username, vmName);
    }

    public void StopAllVms()
    {
        _qemuManager.StopAllVms();
    }
}