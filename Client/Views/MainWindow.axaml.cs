using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Client.Views;

public partial class MainWindow : Window
{
    public static object? StartScreenContent;
    public static HomePageView? SavedHomePage;
    public static string? CurrentUser;

    public MainWindow()
    {
        InitializeComponent();

        // Save the original UI right after it loads
        StartScreenContent = this.Content;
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
}