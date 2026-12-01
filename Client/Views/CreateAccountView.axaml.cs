using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using System;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace Client.Views;

public partial class CreateAccountView : UserControl
{
    private const string EyeOpenData = "M12,9A3,3 0 0,0 9,12A3,3 0 0,0 12,15A3,3 0 0,0 15,12A3,3 0 0,0 12,9M12,17A5,5 0 0,1 7,12A5,5 0 0,1 12,7A5,5 0 0,1 17,12A5,5 0 0,1 12,17M12,4.5C7,4.5 2.73,7.61 1,12C2.73,16.39 7,19.5 12,19.5C17,19.5 21.27,16.39 23,12C21.27,7.61 17,4.5 12,4.5Z";
    private const string EyeClosedData = "M11.83,9L15,12.16C15,12.11 15,12.05 15,12A3,3 0 0,0 12,9C11.94,9 11.89,9 11.83,9M7.53,9.8L9.08,11.35C9.03,11.56 9,11.77 9,12A3,3 0 0,0 12,15C12.22,15 12.44,14.97 12.65,14.92L14.2,16.47C13.53,16.8 12.79,17 12,17A5,5 0 0,1 7,12C7,11.21 7.2,10.47 7.53,9.8M2,4.27L4.28,6.55L4.73,7C3.08,8.3 1.78,10 1,12C2.73,16.39 7,19.5 12,19.5C13.55,19.5 15.03,19.2 16.38,18.66L16.81,19.08L19.73,22L21,20.73L3.27,3M12,7A5,5 0 0,1 17,12C17,12.64 16.87,13.26 16.64,13.82L19.57,16.75C21.07,15.5 22.27,13.86 23,12C21.27,7.61 17,4.5 12,4.5C10.6,4.5 9.26,4.75 8,5.2L10.17,7.35C10.74,7.13 11.35,7 12,7Z";

    private bool _showPassword;
    private bool _showConfirmPassword;

    public CreateAccountView()
    {
        InitializeComponent();
    }

    private void BackButton_Click(object? sender, RoutedEventArgs e)
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window != null)
        {
            window.Content = MainWindow.StartScreenContent;
        }
    }

    private void Signup_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            SubmitSignup_Click(sender, e);
    }

    private void TogglePassword_Click(object? sender, RoutedEventArgs e)
    {
        _showPassword = !_showPassword;
        Password.PasswordChar = _showPassword ? '\0' : '•';
        PasswordEyeIcon.Data = StreamGeometry.Parse(_showPassword ? EyeClosedData : EyeOpenData);
    }

    private void ToggleConfirmPassword_Click(object? sender, RoutedEventArgs e)
    {
        _showConfirmPassword = !_showConfirmPassword;
        ConfirmPassword.PasswordChar = _showConfirmPassword ? '\0' : '•';
        ConfirmEyeIcon.Data = StreamGeometry.Parse(_showConfirmPassword ? EyeClosedData : EyeOpenData);
    }

    private void Input_TextChanged(object? sender, TextChangedEventArgs e)
    {
        SignupErrorBanner.IsVisible = false;
    }

    private void ShowError(string message)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            SignupErrorText.Text = message;
            SignupErrorBanner.IsVisible = true;
        });
    }

    private async void SubmitSignup_Click(object? sender, RoutedEventArgs e)
    {
        SignupErrorBanner.IsVisible = false;

        string email = (Username.Text?.Trim() ?? "").ToLowerInvariant();
        string password = Password.Text ?? "";
        string confirm = ConfirmPassword.Text ?? "";

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            ShowError("Please enter an email and password.");
            return;
        }

        if (!email.Contains('@') || !email.Contains('.') || email.Contains(':'))
        {
            ShowError("Email doesn't exist.");
            return;
        }

        if (password.Length < 8)
        {
            ShowError("Password must be at least 8 characters long.");
            return;
        }

        if (password != confirm)
        {
            ShowError("Passwords do not match.");
            return;
        }

        await SendRegisterRequestAsync(email, password);
    }

    private async Task SendRegisterRequestAsync(string email, string password)
    {
        try
        {
            using TcpClient client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", 5000);

            string credentials = $"{email}:{password}";
            byte[] credentialsBytes = Encoding.UTF8.GetBytes(credentials);
            byte[] payload = new byte[credentialsBytes.Length + 1];

            payload[0] = 2;
            Array.Copy(credentialsBytes, 0, payload, 1, credentialsBytes.Length);

            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(payload, 0, payload.Length);
            Console.WriteLine("Binary request sent to server! Waiting for response...");

            byte[] responseBuffer = new byte[4096];
            int bytesRead = await stream.ReadAsync(responseBuffer, 0, responseBuffer.Length);

            if (bytesRead > 0 && responseBuffer[0] == 1) // 1 means Success
            {
                Console.WriteLine("Server approved! Navigating to Home Page...");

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
            else // 0 means Fail
            {
                string errorMessage = bytesRead > 1
                    ? Encoding.UTF8.GetString(responseBuffer, 1, bytesRead - 1)
                    : "An account with this email already exists.";

                Console.WriteLine($"Server rejected registration: {errorMessage}");
                ShowError(errorMessage);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Network error: {ex.Message}");
            ShowError("Could not connect to the server.");
        }
    }
}