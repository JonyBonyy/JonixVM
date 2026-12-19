using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Server.Managers;

public class AccountManager
{
    private static readonly string ConnString =
        Environment.GetEnvironmentVariable("JONIXVM_DB_CONN")
        ?? throw new InvalidOperationException("JONIXVM_DB_CONN environment variable is not set.");

    private static readonly ConcurrentDictionary<string, (string Code, DateTime ExpiresUtc)> ResetCodes = new();

    private static readonly string SmtpEmail = Environment.GetEnvironmentVariable("JONIXVM_SMTP_EMAIL") ?? "";
    private static readonly string SmtpAppPassword = Environment.GetEnvironmentVariable("JONIXVM_SMTP_PASSWORD") ?? "";

    public async Task<(bool Success, string Message)> RegisterUserAsync(string rawEmail, string password, bool skipEmailExistenceCheck = false)
    {
        string email = rawEmail.Trim().ToLowerInvariant();

        if (!skipEmailExistenceCheck && !await DoesEmailExistAsync(email))
            return (false, "Email doesn't exist.");

        try
        {
            await using var conn = new NpgsqlConnection(ConnString);
            await conn.OpenAsync();

            // Explicitly check if an account with this email already exists
            await using (var checkCmd = new NpgsqlCommand("SELECT 1 FROM users WHERE email = @email", conn))
            {
                checkCmd.Parameters.AddWithValue("email", email);
                if (await checkCmd.ExecuteScalarAsync() != null)
                    return (false, "An account with this email already exists.");
            }

            string hashedPassword = BCrypt.Net.BCrypt.HashPassword(password);

            string query = "INSERT INTO users (email, password_hash) VALUES (@email, @password)";
            await using var cmd = new NpgsqlCommand(query, conn);
            cmd.Parameters.AddWithValue("email", email);
            cmd.Parameters.AddWithValue("password", hashedPassword);

            await cmd.ExecuteNonQueryAsync();
            return (true, "Account created.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Database Error (Registration): {ex.Message}");
            return (false, "Database error during registration.");
        }
    }

    public async Task<(bool Success, string Message)> LoginUserAsync(string rawEmail, string password)
    {
        string email = rawEmail.Trim().ToLowerInvariant();

        if (!await DoesEmailExistAsync(email))
            return (false, "Email doesn't exist.");

        try
        {
            await using var conn = new NpgsqlConnection(ConnString);
            await conn.OpenAsync();

            string query = "SELECT password_hash FROM users WHERE email = @email";
            await using var cmd = new NpgsqlCommand(query, conn);
            cmd.Parameters.AddWithValue("email", email);

            await using var reader = await cmd.ExecuteReaderAsync();

            if (!await reader.ReadAsync())
                return (false, "Email or Password are incorrect.");

            string storedHash = reader.GetString(0);
            bool isPasswordCorrect = BCrypt.Net.BCrypt.Verify(password, storedHash);

            return isPasswordCorrect
                ? (true, "Login successful.")
                : (false, "Email or Password are incorrect.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Database Error (Login): {ex.Message}");
            return (false, "Database error during login.");
        }
    }

    public async Task<(bool Success, string Message)> SendPasswordResetCodeAsync(string rawEmail)
    {
        string email = rawEmail.Trim().ToLowerInvariant();

        if (!await DoesEmailExistAsync(email))
            return (false, "Email doesn't exist.");

        try
        {
            await using var conn = new NpgsqlConnection(ConnString);
            await conn.OpenAsync();

            await using var checkCmd = new NpgsqlCommand("SELECT 1 FROM users WHERE email = @email", conn);
            checkCmd.Parameters.AddWithValue("email", email);

            object? found = await checkCmd.ExecuteScalarAsync();
            if (found == null)
                return (false, "No user with that email was found.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Database Error (Password Reset Check): {ex.Message}");
            return (false, "Database error while checking email.");
        }

        string code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        ResetCodes[email] = (code, DateTime.UtcNow.AddMinutes(10));

        // Always log to Server console so you can test locally even before setting SMTP env vars
        Console.WriteLine($"[PasswordReset] 6-digit code for {email}: {code}");

        if (string.IsNullOrWhiteSpace(SmtpEmail) || string.IsNullOrWhiteSpace(SmtpAppPassword))
            return (true, "Reset code generated (check Server console until SMTP is configured).");

        try
        {
            using var smtp = new SmtpClient("smtp.gmail.com", 587)
            {
                EnableSsl = true,
                Credentials = new NetworkCredential(SmtpEmail, SmtpAppPassword)
            };

            using var mail = new MailMessage(SmtpEmail, email)
            {
                Subject = "JonixVM Password Reset Code",
                Body = $"Your JonixVM password reset code is: {code}\n\nThis code expires in 10 minutes."
            };

            await smtp.SendMailAsync(mail);
            return (true, "A 6-digit reset code was sent to your email.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[PasswordReset] SMTP error: {ex.Message}");
            return (false, "Failed to send reset email. Check SMTP environment variables.");
        }
    }

    public async Task<(bool Success, string Message)> ResetPasswordAsync(string rawPayload)
    {
        string[] parts = rawPayload.Split('|', 3);
        if (parts.Length < 3)
            return (false, "Invalid password reset request.");

        string email = parts[0].Trim().ToLowerInvariant();
        string code = parts[1].Trim();
        string newPassword = parts[2];

        if (!await DoesEmailExistAsync(email))
            return (false, "Email doesn't exist.");

        if (newPassword.Length < 8)
            return (false, "Password must be at least 8 characters long.");

        if (!ResetCodes.TryGetValue(email, out var entry) || entry.ExpiresUtc < DateTime.UtcNow)
        {
            ResetCodes.TryRemove(email, out _);
            return (false, "Reset code expired or not requested.");
        }

        if (entry.Code != code)
            return (false, "Invalid 6-digit reset code.");

        try
        {
            string hashedPassword = BCrypt.Net.BCrypt.HashPassword(newPassword);

            await using var conn = new NpgsqlConnection(ConnString);
            await conn.OpenAsync();

            string query = "UPDATE users SET password_hash = @password WHERE email = @email";
            await using var cmd = new NpgsqlCommand(query, conn);
            cmd.Parameters.AddWithValue("password", hashedPassword);
            cmd.Parameters.AddWithValue("email", email);

            int rows = await cmd.ExecuteNonQueryAsync();
            if (rows == 0)
                return (false, "No user with that email was found.");

            ResetCodes.TryRemove(email, out _);
            return (true, "Password updated! You can now log in.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Database Error (Password Reset Update): {ex.Message}");
            return (false, "Failed to update password in database.");
        }
    }

    private static async Task<bool> DoesEmailExistAsync(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Contains(' ') || email.Contains(':'))
            return false;

        if (!MailAddress.TryCreate(email, out var parsed) || parsed.Address != email)
            return false;

        string[] parts = email.Split('@');
        if (parts.Length != 2)
            return false;

        string local = parts[0];
        string domain = parts[1];

        int lastDot = domain.LastIndexOf('.');
        if (lastDot <= 0 || lastDot >= domain.Length - 2)
            return false;

        // Enforce Google's official Gmail username rules
        if (domain is "gmail.com" or "googlemail.com")
        {
            if (local.Length < 6 || local.Length > 30)
                return false;

            if (local.StartsWith('.') || local.EndsWith('.') || local.Contains(".."))
                return false;

            foreach (char c in local)
            {
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.'))
                    return false;
            }

            return true;
        }

        // For non-Gmail domains, verify that real DNS mail (MX) or host records exist
        try
        {
            if (await HasMxRecordAsync(domain))
                return true;

            var hostEntry = await Dns.GetHostEntryAsync(domain);
            return hostEntry.AddressList.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> HasMxRecordAsync(string domain)
    {
        try
        {
            using var udp = new UdpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

            byte[] txId = RandomNumberGenerator.GetBytes(2);
            var packet = new List<byte>(64)
            {
                txId[0], txId[1], // Transaction ID
                0x01, 0x00,       // Standard recursive query
                0x00, 0x01,       // QDCOUNT = 1
                0x00, 0x00,       // ANCOUNT = 0
                0x00, 0x00,       // NSCOUNT = 0
                0x00, 0x00        // ARCOUNT = 0
            };

            foreach (string label in domain.Split('.'))
            {
                byte[] labelBytes = Encoding.ASCII.GetBytes(label);
                if (labelBytes.Length == 0 || labelBytes.Length > 63)
                    return false;
                packet.Add((byte)labelBytes.Length);
                packet.AddRange(labelBytes);
            }

            packet.Add(0x00);       // End of QNAME
            packet.AddRange([0x00, 0x0F]); // QTYPE = MX (15)
            packet.AddRange([0x00, 0x01]); // QCLASS = IN (1)

            byte[] queryBytes = packet.ToArray();
            await udp.SendAsync(queryBytes, new IPEndPoint(IPAddress.Parse("1.1.1.1"), 53), cts.Token);

            var result = await udp.ReceiveAsync(cts.Token);
            byte[] res = result.Buffer;

            if (res.Length < 12)
                return false;

            int rcode = res[3] & 0x0F;
            int answerCount = (res[6] << 8) | res[7];
            return rcode == 0 && answerCount > 0;
        }
        catch
        {
            return false;
        }
    }
}