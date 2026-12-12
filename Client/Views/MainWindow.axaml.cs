using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Client.Managers;

namespace Client.Views;

public partial class MainWindow : Window
{
    public static object? StartScreenContent;
    public static HomePageView? SavedHomePage;

    private static string? _currentUser;
    public static string? CurrentUser
    {
        get => _currentUser;
        set
        {
            _currentUser = value;
            HomePageView.SaveSession(value);
            SavedHomePage?.RefreshUsersIfVisible();
        }
    }

    public MainWindow()
    {
        InitializeComponent();

        // Save the original login UI right after it loads so Log Out can return to it
        StartScreenContent = this.Content;

        if (HomePageView.TryRestoreSavedSession())
        {
            SavedHomePage = new HomePageView();
            SavedHomePage.UpdateAuthButton();
            this.Content = SavedHomePage;
            _ = SavedHomePage.LoadCloudVmsAsync();
        }
    }

    private void NavigateToLogin_Click(object? sender, RoutedEventArgs e)
    {
        this.Content = new LoginView();
    }

    private void NavigateToSignup_Click(object? sender, RoutedEventArgs e)
    {
        this.Content = new CreateAccountView();
    }

    private void NavigateToHomePage_Click(object? sender, RoutedEventArgs e)
    {
        SavedHomePage ??= new HomePageView();
        this.Content = SavedHomePage;
    }

    private async void GoogleLogin_Click(object? sender, RoutedEventArgs e)
    {
        await RunOAuthAsync("Google", OAuthManager.LoginWithGoogleAsync());
    }

    private async void GitHubLogin_Click(object? sender, RoutedEventArgs e)
    {
        await RunOAuthAsync("GitHub", OAuthManager.LoginWithGitHubAsync());
    }

    private async Task RunOAuthAsync(string provider, Task<(bool Success, string Result)> authTask)
    {
        ShowOAuthBanner($"Waiting for {provider} sign-in in your browser...", isError: false);

        var (success, result) = await authTask;

        if (!success)
        {
            ShowOAuthBanner(result, isError: true);
            return;
        }

        OAuthStatusBanner.IsVisible = false;

        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            CurrentUser = result;

            var homePage = SavedHomePage ?? new HomePageView();
            SavedHomePage = homePage;

            homePage.UpdateAuthButton();
            Content = homePage;
            await homePage.LoadCloudVmsAsync();
        });
    }

    private void ShowOAuthBanner(string message, bool isError)
    {
        OAuthStatusText.Text = message;
        OAuthStatusBanner.Background = SolidColorBrush.Parse(isError ? "#FDECEC" : "#EAF5F5");
        OAuthStatusBanner.BorderBrush = SolidColorBrush.Parse(isError ? "#F5C6CB" : "#C5DCE2");
        OAuthStatusText.Foreground = SolidColorBrush.Parse(isError ? "#C93B37" : "#2A4552");
        OAuthStatusBanner.IsVisible = true;
    }
}