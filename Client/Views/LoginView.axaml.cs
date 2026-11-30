using Avalonia.Controls;
using Avalonia.Interactivity;
using System;
using System.Text;
using System.Net.Sockets;
using Avalonia.Input;
using System.Threading.Tasks;

namespace Client.Views;

public partial class LoginView : UserControl
{
    public LoginView()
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
    
    private void Login_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            SubmitLogin_Click(sender, e);
    }

    private void Input_TextChanged(object? sender, TextChangedEventArgs e)
    {
        LoginErrorText.IsVisible = false;
    }

    private void ShowError(string message)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            LoginErrorText.Text = message;
            LoginErrorText.IsVisible = true;
        });
    }

    private async void SubmitLogin_Click(object? sender, RoutedEventArgs e)
    {
        LoginErrorText.IsVisible = false;

        string username = Username.Text?.Trim() ?? "";
        string password = Password.Text ?? "";

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            ShowError("Please enter a username and password.");
            return;
        }

        if (username.Contains(':'))
        {
            ShowError("Invalid username or password.");
            return;
        }

        try
        {
            using TcpClient client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", 5000);

            string credentials = $"{username}:{password}";
            byte[] credentialsBytes = Encoding.UTF8.GetBytes(credentials);
            byte[] payload = new byte[credentialsBytes.Length + 1];

            payload[0] = 1;
            Array.Copy(credentialsBytes, 0, payload, 1, credentialsBytes.Length);

            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(payload, 0, payload.Length);
            Console.WriteLine("Binary request sent to server! Waiting for response...");

            byte[] responseBuffer = new byte[1];
            int bytesRead = await stream.ReadAsync(responseBuffer, 0, responseBuffer.Length);

            if (bytesRead > 0 && responseBuffer[0] == 1) // 1 means Success
            {
                Console.WriteLine("Server approved! Navigating to Home Page...");

                Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
                {
                    MainWindow.CurrentUser = username;

                    var window = TopLevel.GetTopLevel(this) as Window;
                    if (window != null)
                    {
                        var homePage = MainWindow.SavedHomePage ?? new HomePageView();
                        MainWindow.SavedHomePage = homePage;

                        homePage.UpdateAuthButton();
                        window.Content = homePage;
                        await homePage.LoadCloudVmsAsync();
                    }
                });
            }
            else // 0 means Fail
            {
                Console.WriteLine("Server rejected the request. Invalid credentials.");
                ShowError("Invalid username or password.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Network error: {ex.Message}");
            ShowError("Could not connect to the server.");
        }
    }
}