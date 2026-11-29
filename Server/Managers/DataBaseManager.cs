using System;
using System.Threading.Tasks;
using Npgsql;

namespace Server.Managers;

public class DatabaseManager
{
    private readonly string _connectionString = "Host=localhost;Port=5432;Username=postgres;Password=1Jonix2VM3;Database=jonixvm";

    public async Task<bool> TestConnectionAsync()
    {
        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            Console.WriteLine("Successfully connected to the PostgreSQL database");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Database connection failed: {ex.Message}");
            return false;
        }
    }
}