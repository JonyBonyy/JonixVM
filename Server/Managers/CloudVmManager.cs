using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Npgsql;
using Server.Models;

namespace Server.Managers;

public class CloudVmManager
{
    private const string ConnString = "Host=localhost;Port=5432;Username=postgres;Password=1Jonix2VM3;Database=jonixvm";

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

    public async Task<string> GetCloudVmsJsonAsync(string username)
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
                vms.Add(new VmConfig
                {
                    Id = reader.GetString(0),
                    Name = reader.GetString(1),
                    IsoOrImage = reader.GetString(2),
                    IsCloud = true
                });
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Database Error (Get Cloud VMs): {ex.Message}");
        }

        return JsonSerializer.Serialize(vms);
    }

    public async Task<bool> SaveCloudVmsJsonAsync(string username, string json)
    {
        try
        {
            var vms = JsonSerializer.Deserialize<List<VmConfig>>(json) ?? new List<VmConfig>();

            await using var conn = new NpgsqlConnection(ConnString);
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();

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
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Database Error (Save Cloud VMs): {ex.Message}");
            return false;
        }
    }
}