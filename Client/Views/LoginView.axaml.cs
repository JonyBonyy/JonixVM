using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using System;
using System.Net.Mail;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Client.Views;

public partial class LoginView : UserControl
{
    private const string EyeOpenData = "M12,9A3,3 0 0,0 9,12A3,3 0 0,0 12,15A3,3 0 0,0 15,12A3,3 0 0,0 12,9M12,17A5,5 0 0,1 7,12A5,5 0 0,1 12,7A5,5 0 0,1 17,12A5,5 0 0,1 12,17M12,4.5C7,4.5 2.73,7.61 1,12C2.73,16.39 7,19.5 12,19.5C17,19.5 21.27,16.39 23,12C21.27,7.61 17,4.5 12,4.5Z";
    private const string EyeClosedData = "M11.83,9L15,12.16C15,12.11 15,12.05 15,12A3,3 0 0,0 12,9C11.94,9 11.89,9 11.83,9M7.53,9.8L9.08,11.35C9.03,11.56 9,11.77 9,12A3,3 0 0,0 12,15C12.22,15 12.44,14.97 12.65,14.92L14.2,16.47C13.53,16.8 12.79,17 12,17A5,5 0 0,1 7,12C7,11.21 7.2,10.47 7.53,9.8M2,4.27L4.28,6.55L4.73,7C3.08,8.3 1.78,10 1,12C2.73,16.39 7,19.5 12,19.5C13.55,19.5 15.03,19.2 16.38,18.66L16.81,19.08L19.73,22L21,20.73L3.27,3M12,7A5,5 0 0,1 17,12C17,12.64 16.87,13.26 16.64,13.82L19.57,16.75C21.07,15.5 22.27,13.86 23,12C21.27,7.61 17,4.5 12,4.5C10.6,4.5 9.26,4.75 8,5.2L10.17,7.35C10.74,7.13 11.35,7 12,7Z";

    private const int ResetCooldownSeconds = 30;
    private static DateTime _resetCooldownEndUtc = DateTime.MinValue;

    private CancellationTokenSource? _cooldownCts;
    private bool _showPassword;
    private bool _showNewPassword;

    public LoginView()
    {
        InitializeComponent();
    }

    private void BackButton_Click(object? sender, RoutedEventArgs e)
    {
        if (ForgotPasswordPanel.IsVisible)
        {
            SwitchToLoginMode();
            return;
        }

        _cooldownCts?.Cancel();
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window != null)
        {
            window.Content = MainWindow.StartScreenContent;
        }
    }

    private void Login_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && LoginFieldsPanel.IsVisible)
            SubmitLogin_Click(sender, e);
    }

    private void TogglePassword_Click(object? sender, RoutedEventArgs e)
    {
        _showPassword = !_showPassword;
        Password.PasswordChar = _showPassword ? '\0' : '•';
        PasswordEyeIcon.Data = StreamGeometry.Parse(_showPassword ? EyeClosedData : EyeOpenData);
    }

    private void ToggleNewPassword_Click(object? sender, RoutedEventArgs e)
    {
        _showNewPassword = !_showNewPassword;
        NewPassword.PasswordChar = _showNewPassword ? '\0' : '•';
        NewPasswordEyeIcon.Data = StreamGeometry.Parse(_showNewPassword ? EyeClosedData : EyeOpenData);
    }

    private void Input_TextChanged(object? sender, TextChangedEventArgs e)
    {
        LoginErrorBanner.IsVisible = false;
    }

    private void ShowBanner(string message, bool isError = true)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            LoginErrorBanner.Background = Brush.Parse(isError ? "#FDECEC" : "#EAF6EE");
            LoginErrorBanner.BorderBrush = Brush.Parse(isError ? "#F5C6CB" : "#B7E1C4");
            LoginErrorText.Foreground = Brush.Parse(isError ? "#C93B37" : "#236B3B");
            LoginErrorText.Text = message;
            LoginErrorBanner.IsVisible = true;
        });
    }

    private static bool IsValidEmailFormat(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Contains(' ') || email.Contains(':'))
            return false;

        if (!MailAddress.TryCreate(email, out var parsed) || parsed.Address != email)
            return false;

        string[] parts = email.Split('@');
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            return false;

        int lastDot = parts[1].LastIndexOf('.');
        return lastDot > 0 && lastDot < parts[1].Length - 2 && !parts[1].Contains("..");
    }

    private void ForgotPassword_Click(object? sender, RoutedEventArgs e)
    {
        HeaderTitle.Text = "Reset Password";
        HeaderTitle.FontSize = 28;
        ResetEmail.Text = Username.Text?.Trim() ?? "";
        ResetCode.Text = string.Empty;
        NewPassword.Text = string.Empty;
        VerifyResetPanel.IsVisible = false;
        LoginFieldsPanel.IsVisible = false;
        ForgotPasswordPanel.IsVisible = true;
        LoginErrorBanner.IsVisible = false;

        if (DateTime.UtcNow < _resetCooldownEndUtc)
            StartCooldownTimer();
        else
        {
            SendCodeButton.Content = "Send 6-Digit Reset Code";
            SendCodeButton.IsEnabled = true;
        }
    }

    private void SwitchToLoginMode(string? statusMessage = null)
    {
        _cooldownCts?.Cancel();
        HeaderTitle.Text = "Log In";
        HeaderTitle.FontSize = 35;
        ForgotPasswordPanel.IsVisible = false;
        LoginFieldsPanel.IsVisible = true;

        if (string.IsNullOrWhiteSpace(statusMessage))
            LoginErrorBanner.IsVisible = false;
        else
            ShowBanner(statusMessage, isError: false);
    }

    private async void SubmitLogin_Click(object? sender, RoutedEventArgs e)
    {
        LoginErrorBanner.IsVisible = false;

        string email = (Username.Text?.Trim() ?? "").ToLowerInvariant();
        string password = Password.Text ?? "";

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            ShowBanner("Please enter your email and password.");
            return;
        }

        if (!IsValidEmailFormat(email))
        {
            ShowBanner("Invalid email.");
            return;
        }

        await SendLoginRequestAsync(email, password);
    }

    private async Task SendLoginRequestAsync(string email, string password)
    {
        try
        {
            using TcpClient client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", 5000);

            string credentials = $"{email}:{password}";
            byte[] credentialsBytes = Encoding.UTF8.GetBytes(credentials);
            byte[] payload = new byte[credentialsBytes.Length + 1];

            payload[0] = 1;
            Array.Copy(credentialsBytes, 0, payload, 1, credentialsBytes.Length);

            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(payload, 0, payload.Length);

            byte[] responseBuffer = new byte[4096];
            int bytesRead = await stream.ReadAsync(responseBuffer, 0, responseBuffer.Length);

            if (bytesRead > 0 && responseBuffer[0] == 1)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    MainWindow.CurrentUser = email;

                    var window = TopLevel.GetTopLevel(this) as Window;
                    if (window != null)
                    {
                        var homePage = MainWindow.SavedHomePage ?? new HomePageView();
                        MainWindow.SavedHomePage = homePage;

                        homePage.UpdateAuthButton();
                        _ = homePage.LoadCloudVmsAsync();

                        window.Content = homePage;
                    }
                });
            }
            else
            {
                string errorMessage = bytesRead > 1
                    ? Encoding.UTF8.GetString(responseBuffer, 1, bytesRead - 1)
                    : "No user with that email was found.";

                ShowBanner(errorMessage);
            }
        }
        catch (Exception)
        {
            ShowBanner("Could not connect to the server.");
        }
    }

    private async void SendResetCode_Click(object? sender, RoutedEventArgs e)
    {
        if (DateTime.UtcNow < _resetCooldownEndUtc)
            return;

        string email = (ResetEmail.Text?.Trim() ?? "").ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(email))
        {
            ShowBanner("Please enter your email.");
            return;
        }

        if (!IsValidEmailFormat(email))
        {
            ShowBanner("Invalid email.");
            return;
        }

        SendCodeButton.IsEnabled = false;
        SendCodeButton.Content = "Sending...";

        var (success, message) = await SendServerCommandAsync(7, email);

        ShowBanner(message, isError: !success);
        if (success)
        {
            VerifyResetPanel.IsVisible = true;
            _resetCooldownEndUtc = DateTime.UtcNow.AddSeconds(ResetCooldownSeconds);
            StartCooldownTimer();
        }
        else
        {
            SendCodeButton.Content = "Send 6-Digit Reset Code";
            SendCodeButton.IsEnabled = true;
        }
    }

    private async void ConfirmResetPassword_Click(object? sender, RoutedEventArgs e)
    {
        string email = (ResetEmail.Text?.Trim() ?? "").ToLowerInvariant();
        string code = ResetCode.Text?.Trim() ?? "";
        string newPass = NewPassword.Text ?? "";

        if (!IsValidEmailFormat(email))
        {
            ShowBanner("Invalid email.");
            return;
        }

        if (code.Length != 6)
        {
            ShowBanner("Please enter the 6-digit reset code.");
            return;
        }

        if (newPass.Length < 8)
        {
            ShowBanner("New password must be at least 8 characters long.");
            return;
        }

        var (success, message) = await SendServerCommandAsync(8, $"{email}|{code}|{newPass}");
        if (success)
        {
            Username.Text = email;
            Password.Text = string.Empty;
            SwitchToLoginMode(message);
        }
        else
        {
            ShowBanner(message, isError: true);
        }
    }

    private async void StartCooldownTimer()
    {
        _cooldownCts?.Cancel();
        _cooldownCts = new CancellationTokenSource();
        var token = _cooldownCts.Token;

        SendCodeButton.IsEnabled = false;

        try
        {
            while (!token.IsCancellationRequested)
            {
                int secondsLeft = (int)Math.Ceiling((_resetCooldownEndUtc - DateTime.UtcNow).TotalSeconds);
                if (secondsLeft <= 0)
                    break;

                SendCodeButton.Content = $"Resend Code ({secondsLeft}s)";
                await Task.Delay(1000, token);
            }
        }
        catch (TaskCanceledException)
        {
            return;
        }

        if (!token.IsCancellationRequested)
        {
            SendCodeButton.Content = "Send 6-Digit Reset Code";
            SendCodeButton.IsEnabled = true;
        }
    }

    private static async Task<(bool Success, string Result)> SendServerCommandAsync(byte opcode, string text)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", 5000);

            byte[] textBytes = Encoding.UTF8.GetBytes(text);
            byte[] payload = new byte[textBytes.Length + 1];
            payload[0] = opcode;
            Array.Copy(textBytes, 0, payload, 1, textBytes.Length);

            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(payload, 0, payload.Length);

            byte[] responseBuffer = new byte[4096];
            int bytesRead = await stream.ReadAsync(responseBuffer, 0, responseBuffer.Length);

            if (bytesRead == 0)
                return (false, "Empty response from server.");

            bool success = responseBuffer[0] == 1;
            string message = bytesRead > 1
                ? Encoding.UTF8.GetString(responseBuffer, 1, bytesRead - 1)
                : (success ? "OK" : "Server rejected the request.");

            return (success, message);
        }
        catch (Exception)
        {
            return (false, "Could not connect to the JonixVM server (port 5000).");
        }
    }
}