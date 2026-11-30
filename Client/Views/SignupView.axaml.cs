using Avalonia.Controls;
using Avalonia.Interactivity;
using System;
using System.Text;
using System.Net.Sockets;
using System.Threading.Tasks;
using Avalonia.Input;

namespace Client.Views;

public partial class SignupView : UserControl
{
    public SignupView()
    {
        InitializeComponent();
    }
    
    private void BackButton_Click(object? sender, RoutedEventArgs e)
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window != null)
        {
            // Instantly swap the view back to the saved start screen
            window.Content = MainWindow.StartScreenContent;
        }
    }
    
    private void Signup_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            SubmitSignup_Click(sender, e);
    }

    private void Input_TextChanged(object? sender, TextChangedEventArgs e)
    {
        SignupErrorText.IsVisible = false;
    }

    private void ShowError(string message)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            SignupErrorText.Text = message;
            SignupErrorText.IsVisible = true;
        });
    }

    private async void SubmitSignup_Click(object? sender, RoutedEventArgs e)
    {
        SignupErrorText.IsVisible = false;

        // 1. Read the input data from the UI
        string username = Username.Text?.Trim() ?? "";
        string password = Password.Text ?? "";
        string confirm = ConfirmPassword.Text ?? "";

        // 2. Basic validation
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            ShowError("Please enter a username and password.");
            return;
        }

        if (username.Contains(':'))
        {
            ShowError("Username cannot contain ':'.");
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

        // 3. Send the data to the server
        await SendRegisterRequestAsync(username, password);
    }

    private async Task SendRegisterRequestAsync(string username, string password)
    {
        try
        {
            // instead of writing client.Close(); at the end I used using so it will close it by itself when the task is finished.
            using TcpClient client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", 5000);
            
            string credentials = $"{username}:{password}";
            byte[] credentialsBytes = Encoding.UTF8.GetBytes(credentials);
            byte[] payload = new byte[credentialsBytes.Length + 1];
            
            payload[0] = 2;
            Array.Copy(credentialsBytes, 0, payload, 1, credentialsBytes.Length);
            
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(payload, 0, payload.Length);
            Console.WriteLine("Binary request sent to server! Waiting for response...");

            // --- Wait for the server's response ---
            byte[] responseBuffer = new byte[1];
            int bytesRead = await stream.ReadAsync(responseBuffer, 0, responseBuffer.Length);

            if (bytesRead > 0 && responseBuffer[0] == 1) // 1 means Success
            {
                Console.WriteLine("Server approved! Navigating to Home Page...");

                // Navigate to the HomePageView safely on the UI thread
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    MainWindow.CurrentUser = username;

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
                Console.WriteLine("Server rejected the request. Invalid credentials or username taken.");
                ShowError("This username is already taken.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Network error: {ex.Message}");
            ShowError("Could not connect to the server.");
        }
    }
}