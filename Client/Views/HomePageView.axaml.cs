using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Client.Managers;
using Client.Models;

namespace Client.Views;

public partial class HomePageView : UserControl
{
    private enum DashboardSection { CloudVms, LocalVms, Users }

    private const int TotalSteps = 4;
    private int _currentStep = 1;
    private int _maxCores;
    private long _maxRamMb;
    private long _maxDiskGb;

    private DashboardSection _activeSection = DashboardSection.CloudVms;
    private VmConfig? _editingVm;
    private string? _removingUserEmail;

    private readonly CloudVmManager _cloudVmManager = new();
    private static readonly List<VmConfig> _cloudVms = new();
    private static readonly List<VmConfig> _localVms = new();
    private static readonly List<string> _savedUsers = new();
    private static bool _isAddingUser;

    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "JonixVM");

    private static readonly string SessionFilePath = Path.Combine(AppDataDir, "session.txt");
    private static readonly string SavedUsersFilePath = Path.Combine(AppDataDir, "saved_users.txt");

    private readonly DispatcherTimer _cloudStatusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _isPollingCloudVms;

    public HomePageView()
    {
        InitializeComponent();
        InitializeHardwareLimits();
        UpdateAuthButton();

        AttachedToVisualTree += (_, _) =>
        {
            _isAddingUser = false;
            UpdateAuthButton();
            RefreshUsersIfVisible();
        };

        _cloudStatusTimer.Tick += async (_, _) => await PollRunningCloudVmsAsync();
        _cloudStatusTimer.Start();
    }

    public void UpdateAuthButton()
    {
        bool isLoggedIn = !string.IsNullOrWhiteSpace(MainWindow.CurrentUser);
        AuthButton.Content = isLoggedIn ? "Log Out" : "Log In";

        if (isLoggedIn)
        {
            ActivateUserGroup(MainWindow.CurrentUser);
            RefreshUsersIfVisible();
        }
    }

    public void RefreshUsersIfVisible()
    {
        if (VmGridView.IsVisible && _activeSection == DashboardSection.Users)
            RenderDashboardCards();
    }

    public static void SaveSession(string? username)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(username))
            {
                if (File.Exists(SessionFilePath))
                    File.Delete(SessionFilePath);
                return;
            }

            bool addToGroup = _isAddingUser;
            _isAddingUser = false;
            ActivateUserGroup(username, mergeIntoCurrentGroup: addToGroup);

            Directory.CreateDirectory(AppDataDir);
            File.WriteAllText(SessionFilePath, username.Trim());
        }
        catch { }
    }

    public static bool TryRestoreSavedSession()
    {
        try
        {
            if (!File.Exists(SessionFilePath))
                return false;

            string savedUser = File.ReadAllText(SessionFilePath).Trim();
            if (string.IsNullOrWhiteSpace(savedUser))
                return false;

            MainWindow.CurrentUser = savedUser;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static List<List<string>> LoadAllGroupsFromDisk()
    {
        var groups = new List<List<string>>();
        try
        {
            if (!File.Exists(SavedUsersFilePath))
                return groups;

            foreach (string line in File.ReadAllLines(SavedUsersFilePath))
            {
                var members = line
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (members.Count > 0)
                    groups.Add(members);
            }
        }
        catch { }
        return groups;
    }

    private static void SaveAllGroupsToDisk(List<List<string>> groups)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            var lines = groups
                .Where(g => g.Count > 0)
                .Select(g => string.Join(",", g));
            File.WriteAllLines(SavedUsersFilePath, lines);
        }
        catch { }
    }

    private static void ActivateUserGroup(string? email, bool mergeIntoCurrentGroup = false)
    {
        if (string.IsNullOrWhiteSpace(email))
            return;

        string trimmed = email.Trim();

        if (!mergeIntoCurrentGroup &&
            _savedUsers.Any(u => string.Equals(u, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var groups = LoadAllGroupsFromDisk();
        int existingIdx = groups.FindIndex(g =>
            g.Any(u => string.Equals(u, trimmed, StringComparison.OrdinalIgnoreCase)));

        if (mergeIntoCurrentGroup)
        {
            var merged = new List<string>(_savedUsers);
            if (existingIdx >= 0)
            {
                foreach (string member in groups[existingIdx])
                {
                    if (!merged.Any(u => string.Equals(u, member, StringComparison.OrdinalIgnoreCase)))
                        merged.Add(member);
                }
            }

            if (!merged.Any(u => string.Equals(u, trimmed, StringComparison.OrdinalIgnoreCase)))
                merged.Add(trimmed);

            groups.RemoveAll(g => g.Any(member =>
                merged.Any(m => string.Equals(m, member, StringComparison.OrdinalIgnoreCase))));

            _savedUsers.Clear();
            _savedUsers.AddRange(merged);
            groups.Add(new List<string>(_savedUsers));
            SaveAllGroupsToDisk(groups);
        }
        else
        {
            _savedUsers.Clear();
            if (existingIdx >= 0)
            {
                _savedUsers.AddRange(groups[existingIdx]);
            }
            else
            {
                _savedUsers.Add(trimmed);
                groups.Add(new List<string>(_savedUsers));
                SaveAllGroupsToDisk(groups);
            }
        }
    }

    // --- Cloud VM Server Sync ---

    public async Task LoadCloudVmsAsync()
    {
        if (string.IsNullOrWhiteSpace(MainWindow.CurrentUser)) return;

        var loaded = await _cloudVmManager.LoadCloudVmsAsync(MainWindow.CurrentUser);
        _cloudVms.Clear();
        _cloudVms.AddRange(loaded);

        if (VmGridView.IsVisible && _activeSection == DashboardSection.CloudVms)
            RenderDashboardCards();
    }

    private async Task SaveCloudVmsAsync()
    {
        if (string.IsNullOrWhiteSpace(MainWindow.CurrentUser)) return;
        await _cloudVmManager.SaveCloudVmsAsync(MainWindow.CurrentUser, _cloudVms);
    }

    private async Task PollRunningCloudVmsAsync()
    {
        if (_isPollingCloudVms || TopLevel.GetTopLevel(this) == null) return;
        if (!VmGridView.IsVisible || _activeSection != DashboardSection.CloudVms) return;
        if (string.IsNullOrWhiteSpace(MainWindow.CurrentUser) || !_cloudVms.Any(v => v.IsRunning)) return;

        _isPollingCloudVms = true;
        try
        {
            var loaded = await _cloudVmManager.LoadCloudVmsAsync(MainWindow.CurrentUser);
            bool changed = loaded.Count != _cloudVms.Count ||
                           loaded.Where((vm, i) =>
                               vm.Id != _cloudVms[i].Id ||
                               vm.Name != _cloudVms[i].Name ||
                               vm.IsoOrImage != _cloudVms[i].IsoOrImage ||
                               vm.IsRunning != _cloudVms[i].IsRunning).Any();

            if (changed)
            {
                bool anyStopped = _cloudVms.Any(oldVm =>
                    oldVm.IsRunning && loaded.Any(newVm => newVm.Name == oldVm.Name && !newVm.IsRunning));

                _cloudVms.Clear();
                _cloudVms.AddRange(loaded);

                if (anyStopped)
                    VmStatusText.IsVisible = false;

                if (VmGridView.IsVisible && _activeSection == DashboardSection.CloudVms)
                    RenderDashboardCards();
            }
        }
        finally
        {
            _isPollingCloudVms = false;
        }
    }

    private void InitializeHardwareLimits()
    {
        _maxCores = Environment.ProcessorCount;
        CoresSlider.Maximum = _maxCores;
        CoresSlider.Value = Math.Min(2, _maxCores);

        long totalBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        _maxRamMb = totalBytes / (1024 * 1024);
        RamSlider.Maximum = _maxRamMb;
        RamSlider.Value = Math.Min(2048, _maxRamMb);

        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(AppContext.BaseDirectory) ?? "/");
            _maxDiskGb = Math.Max(10, drive.AvailableFreeSpace / (1024L * 1024 * 1024));
        }
        catch
        {
            _maxDiskGb = 100;
        }

        DiskSlider.Maximum = _maxDiskGb;
        DiskSlider.Value = Math.Min(20, _maxDiskGb);
        UpdateHardwareLabels();
    }

    private void HardwareSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e) => UpdateHardwareLabels();

    private void UpdateHardwareLabels()
    {
        if (RamValueText != null && RamSlider != null)
            RamValueText.Text = $"{(int)RamSlider.Value} MB / {_maxRamMb} MB";
        if (CoresValueText != null && CoresSlider != null)
            CoresValueText.Text = $"{(int)CoresSlider.Value} / {_maxCores} Cores";
        if (DiskValueText != null && DiskSlider != null)
            DiskValueText.Text = $"{(int)DiskSlider.Value} GB / {_maxDiskGb} GB free";
    }

    // --- Sidebar Navigation & Dashboard Grid ---

    private async void CloudVmsButton_Click(object? sender, RoutedEventArgs e)
    {
        ShowSection(DashboardSection.CloudVms);
        await LoadCloudVmsAsync();
    }

    private void LocalVmsButton_Click(object? sender, RoutedEventArgs e) => ShowSection(DashboardSection.LocalVms);

    private void UsersButton_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(MainWindow.CurrentUser))
        {
            LoginRequiredOverlay.IsVisible = true;
            return;
        }

        ActivateUserGroup(MainWindow.CurrentUser);
        ShowSection(DashboardSection.Users);
    }

    private void CancelCreateForm_Click(object? sender, RoutedEventArgs e) => ShowSection(_activeSection);

    private void DeleteVmButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_editingVm == null) return;
        _removingUserEmail = null;
        DeleteConfirmTitle.Text = "Are you sure you want to delete this VM?";
        DeleteConfirmVmName.Text = $"\"{_editingVm.Name}\" will be permanently removed.";
        DeleteConfirmOverlay.IsVisible = true;
    }

    private void PromptRemoveUser(string email)
    {
        _editingVm = null;
        _removingUserEmail = email;
        DeleteConfirmTitle.Text = "Are you sure you want to remove this user?";
        DeleteConfirmVmName.Text = $"\"{email}\" will be removed from saved users on this device.";
        DeleteConfirmOverlay.IsVisible = true;
    }

    private void CancelDeleteVm_Click(object? sender, RoutedEventArgs e)
    {
        _removingUserEmail = null;
        DeleteConfirmOverlay.IsVisible = false;
    }

    private void ConfirmDeleteVm_Click(object? sender, RoutedEventArgs e)
    {
        DeleteConfirmOverlay.IsVisible = false;

        if (_removingUserEmail != null)
        {
            string targetEmail = _removingUserEmail;
            _removingUserEmail = null;

            _savedUsers.RemoveAll(u => string.Equals(u, targetEmail, StringComparison.OrdinalIgnoreCase));

            var groups = LoadAllGroupsFromDisk();
            foreach (var group in groups)
                group.RemoveAll(u => string.Equals(u, targetEmail, StringComparison.OrdinalIgnoreCase));
            groups.RemoveAll(g => g.Count == 0);
            SaveAllGroupsToDisk(groups);

            ShowSection(DashboardSection.Users);
            return;
        }

        if (_editingVm == null) return;

        bool wasCloud = _editingVm.IsCloud;
        if (wasCloud)
        {
            _cloudVms.Remove(_editingVm);
            _ = SaveCloudVmsAsync();
        }
        else
        {
            _localVms.Remove(_editingVm);
        }

        ShowSection(wasCloud ? DashboardSection.CloudVms : DashboardSection.LocalVms);
    }

    private void ShowSection(DashboardSection section)
    {
        _activeSection = section;
        _editingVm = null;
        _removingUserEmail = null;

        WelcomeText.IsVisible = false;
        CreateVmForm.IsVisible = false;
        CreateCloudVmForm.IsVisible = false;
        DeleteConfirmOverlay.IsVisible = false;
        LoginRequiredOverlay.IsVisible = false;
        VmStatusText.IsVisible = false;
        VmGridView.IsVisible = true;

        VmGridTitle.Text = section switch
        {
            DashboardSection.CloudVms => "Cloud VMs",
            DashboardSection.LocalVms => "Local VMs",
            _ => "Users"
        };

        RenderDashboardCards();
    }

    private void RenderDashboardCards()
    {
        VmCardsPanel.Children.Clear();

        if (_activeSection == DashboardSection.Users)
        {
            foreach (string userEmail in _savedUsers)
            {
                bool isCurrent = string.Equals(userEmail, MainWindow.CurrentUser, StringComparison.OrdinalIgnoreCase);

                VmCardsPanel.Children.Add(BuildDashboardCard(
                    title: userEmail,
                    details: isCurrent ? "● Active User" : "Saved Account",
                    detailsColor: isCurrent ? "#2E7D32" : "#5A7D8E",
                    hint: isCurrent ? "✓ Signed In" : "⇄ Switch User",
                    hintColor: isCurrent ? "#2E7D32" : "#5A7D8E",
                    onClick: async (_, _) =>
                    {
                        if (isCurrent)
                        {
                            ShowStatus($"Already signed in as {userEmail}.", "#5A7D8E");
                            return;
                        }

                        MainWindow.CurrentUser = userEmail;
                        UpdateAuthButton();
                        RenderDashboardCards();
                        ShowStatus($"Switched active user to {userEmail}.", "#2E7D32");
                        await LoadCloudVmsAsync();
                    },
                    onActionClick: isCurrent ? null : () => PromptRemoveUser(userEmail),
                    isRemoveAction: true));
            }

            VmCardsPanel.Children.Add(BuildAddCard("Add User", NavigateToLoginScreen));
            return;
        }

        var vms = _activeSection == DashboardSection.CloudVms ? _cloudVms : _localVms;
        foreach (var vm in vms)
        {
            string osDisplay = vm.IsCloud ? vm.IsoOrImage : Path.GetFileName(vm.IsoOrImage);
            bool isRunning = vm.IsCloud && vm.IsRunning;

            string details = vm.IsCloud
                ? $"OS: {osDisplay}\n{(isRunning ? "● Running" : "Cloud Hosted")}"
                : $"OS: {(string.IsNullOrWhiteSpace(osDisplay) ? "No ISO" : osDisplay)}\n{vm.Cores} Cores • {vm.RamMb} MB\n{vm.DiskGb} GB Disk";

            VmCardsPanel.Children.Add(BuildDashboardCard(
                title: string.IsNullOrWhiteSpace(vm.Name) ? "Unnamed VM" : vm.Name,
                details: details,
                detailsColor: isRunning ? "#2E7D32" : "#5A7D8E",
                hint: isRunning ? "■ Stop VM" : "▶ Start VM",
                hintColor: isRunning ? "#D9534F" : "#5A7D8E",
                onClick: async (btn, hintText) =>
                {
                    if (vm.IsCloud)
                        await ToggleCloudVmAsync(vm, btn, hintText);
                },
                onActionClick: () => OpenEditVmForm(vm)));
        }

        VmCardsPanel.Children.Add(BuildAddCard("Create VM", () =>
        {
            _editingVm = null;
            if (_activeSection == DashboardSection.CloudVms)
            {
                if (string.IsNullOrWhiteSpace(MainWindow.CurrentUser))
                {
                    LoginRequiredOverlay.IsVisible = true;
                    return;
                }
                OpenCloudCreateForm();
            }
            else
            {
                OpenLocalCreateForm();
            }
        }));
    }

    private void ShowStatus(string message, string hexColor)
    {
        VmStatusText.Text = message;
        VmStatusText.Foreground = SolidColorBrush.Parse(hexColor);
        VmStatusText.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private static Control BuildDashboardCard(
        string title,
        string details,
        string detailsColor,
        string hint,
        string hintColor,
        Func<Button, TextBlock, Task> onClick,
        Action? onActionClick = null,
        bool isRemoveAction = false)
    {
        var cardContent = new Grid { RowDefinitions = new RowDefinitions("Auto, *, Auto") };

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = SolidColorBrush.Parse("#2A4552"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 4, onActionClick != null ? 34 : 0, 8)
        };
        Grid.SetRow(titleText, 0);

        var detailsText = new TextBlock
        {
            Text = details,
            FontSize = 13,
            Foreground = SolidColorBrush.Parse(detailsColor),
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(detailsText, 1);

        var hintText = new TextBlock
        {
            Text = hint,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = SolidColorBrush.Parse(hintColor),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        Grid.SetRow(hintText, 2);

        cardContent.Children.Add(titleText);
        cardContent.Children.Add(detailsText);
        cardContent.Children.Add(hintText);

        var mainButton = new Button
        {
            Width = 210,
            Height = 210,
            Padding = new Thickness(18),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = cardContent
        };
        mainButton.Classes.Add("vm-card");
        mainButton.Click += async (_, _) => await onClick(mainButton, hintText);

        var wrapper = new Panel { Width = 210, Height = 210, Margin = new Thickness(0, 0, 20, 20) };
        wrapper.Children.Add(mainButton);

        if (onActionClick != null)
        {
            var actionButton = new Button
            {
                Width = 32,
                Height = 32,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 12, 12, 0),
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = isRemoveAction
                    ? new PathIcon
                    {
                        Data = Geometry.Parse("M6,19A2,2 0 0,0 8,21H16A2,2 0 0,0 18,19V7H6V19M19,4H15.5L14.5,3H9.5L8.5,4H5V6H19V4Z"),
                        Width = 15,
                        Height = 15,
                        Foreground = SolidColorBrush.Parse("#D9534F")
                    }
                    : "⚙",
                FontSize = 16,
                Foreground = SolidColorBrush.Parse("#2A4552")
            };
            actionButton.Classes.Add(isRemoveAction ? "delete-vm" : "card-gear");
            actionButton.Click += (_, _) => onActionClick();
            wrapper.Children.Add(actionButton);
        }

        return wrapper;
    }

    private static Control BuildAddCard(string titleText, Action onClick)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto, *") };

        var title = new TextBlock
        {
            Text = titleText,
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = SolidColorBrush.Parse("#2A4552"),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetRow(title, 0);

        var plus = new TextBlock
        {
            Text = "+",
            FontSize = 72,
            FontWeight = FontWeight.Light,
            Foreground = SolidColorBrush.Parse("#5A7D8E"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 24)
        };
        Grid.SetRow(plus, 1);

        grid.Children.Add(title);
        grid.Children.Add(plus);

        var button = new Button
        {
            Width = 210,
            Height = 210,
            Margin = new Thickness(0, 0, 20, 20),
            Padding = new Thickness(20),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = grid
        };
        button.Classes.Add("vm-card");
        button.Click += (_, _) => onClick();
        return button;
    }

    private async Task ToggleCloudVmAsync(VmConfig vm, Button cardButton, TextBlock hintText)
    {
        if (string.IsNullOrWhiteSpace(MainWindow.CurrentUser))
        {
            LoginRequiredOverlay.IsVisible = true;
            return;
        }

        cardButton.IsEnabled = false;
        hintText.Text = vm.IsRunning ? "Stopping..." : "Starting...";

        try
        {
            var (success, message) = vm.IsRunning
                ? await _cloudVmManager.StopCloudVmAsync(MainWindow.CurrentUser, vm.Name)
                : await _cloudVmManager.StartCloudVmAsync(MainWindow.CurrentUser, vm.Name);

            ShowStatus(message, success ? "#2E7D32" : "#D9534F");
            await LoadCloudVmsAsync();
        }
        finally
        {
            cardButton.IsEnabled = true;
        }
    }

    private void OpenEditVmForm(VmConfig vm)
    {
        _editingVm = vm;
        if (vm.IsCloud)
            OpenCloudCreateForm(vm);
        else
            OpenLocalCreateForm(vm);
    }

    // --- Cloud VM Form ---

    private void OpenCloudCreateForm(VmConfig? existing = null)
    {
        VmGridView.IsVisible = false;
        CreateVmForm.IsVisible = false;
        CreateCloudVmForm.IsVisible = true;

        bool isEditing = existing != null;
        CloudFormTitle.Text = isEditing ? "Edit Cloud VM" : "Create New Cloud VM";
        CreateCloudVmButton.Content = isEditing ? "Save Changes" : "Create Cloud VM";
        DeleteCloudVmButton.IsVisible = isEditing;

        CloudVmNameInput.Text = existing?.Name ?? string.Empty;
        CloudVmNameError.IsVisible = false;
        CreateCloudVmButton.IsEnabled = !string.IsNullOrWhiteSpace(CloudVmNameInput.Text);

        if (existing != null)
        {
            for (int i = 0; i < CloudOsCombo.Items.Count; i++)
            {
                if (CloudOsCombo.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Content?.ToString(), existing.IsoOrImage, StringComparison.OrdinalIgnoreCase))
                {
                    CloudOsCombo.SelectedIndex = i;
                    break;
                }
            }
        }
        else
        {
            CloudOsCombo.SelectedIndex = 0;
        }
    }

    private void CloudVmNameInput_TextChanged(object? sender, TextChangedEventArgs e)
    {
        bool isEmpty = string.IsNullOrWhiteSpace(CloudVmNameInput.Text);
        CloudVmNameError.IsVisible = isEmpty;
        CreateCloudVmButton.IsEnabled = !isEmpty;
    }

    private async void CreateCloudVmButton_Click(object? sender, RoutedEventArgs e)
    {
        string name = CloudVmNameInput.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name))
        {
            CloudVmNameError.IsVisible = true;
            return;
        }

        string selectedOs = (CloudOsCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Ubuntu";

        if (_editingVm != null)
        {
            _editingVm.Name = name;
            _editingVm.IsoOrImage = selectedOs;
        }
        else
        {
            _cloudVms.Add(new VmConfig { Name = name, IsoOrImage = selectedOs, IsCloud = true });
        }

        await SaveCloudVmsAsync();
        ShowSection(DashboardSection.CloudVms);
    }

    // --- Local VM Wizard ---

    private void OpenLocalCreateForm(VmConfig? existing = null)
    {
        VmGridView.IsVisible = false;
        CreateCloudVmForm.IsVisible = false;
        CreateVmForm.IsVisible = true;

        bool isEditing = existing != null;
        LocalFormTitle.Text = isEditing ? "Edit Local VM" : "Create New Local VM";
        DeleteLocalVmButton.IsVisible = isEditing;

        VmNameInput.Text = existing?.Name ?? string.Empty;
        IsoPathInput.Text = existing?.IsoOrImage ?? string.Empty;
        LocalStep1Error.IsVisible = false;

        if (existing != null)
        {
            RamSlider.Value = Math.Clamp(existing.RamMb, RamSlider.Minimum, RamSlider.Maximum);
            CoresSlider.Value = Math.Clamp(existing.Cores, CoresSlider.Minimum, CoresSlider.Maximum);
            DiskSlider.Value = Math.Clamp(existing.DiskGb, DiskSlider.Minimum, DiskSlider.Maximum);
            KvmCheckBox.IsChecked = existing.EnableHardwareAccel;

            for (int i = 0; i < NetworkModeCombo.Items.Count; i++)
            {
                if (NetworkModeCombo.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Content?.ToString(), existing.NetworkMode, StringComparison.OrdinalIgnoreCase))
                {
                    NetworkModeCombo.SelectedIndex = i;
                    break;
                }
            }
        }
        else
        {
            RamSlider.Value = Math.Min(2048, _maxRamMb);
            CoresSlider.Value = Math.Min(2, _maxCores);
            DiskSlider.Value = Math.Min(20, _maxDiskGb);
            NetworkModeCombo.SelectedIndex = 0;
            KvmCheckBox.IsChecked = true;
        }

        _currentStep = 1;
        UpdateStepUI();
    }

    private void LocalStep1_Changed(object? sender, TextChangedEventArgs e)
    {
        if (_currentStep == 1)
        {
            bool valid = IsLocalStep1Valid();
            NextStepButton.IsEnabled = valid;
            LocalStep1Error.IsVisible = !valid;
        }
    }

    private bool IsLocalStep1Valid() =>
        !string.IsNullOrWhiteSpace(VmNameInput.Text) && !string.IsNullOrWhiteSpace(IsoPathInput.Text);

    private async void BrowseIsoButton_Click(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select OS ISO Image",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("ISO Disk Images")
                {
                    Patterns = new[] { "*.iso" },
                    MimeTypes = new[] { "application/x-iso9660-image" }
                }
            }
        });

        if (files.Count > 0)
        {
            string path = files[0].Path.LocalPath;
            if (Path.GetExtension(path).Equals(".iso", StringComparison.OrdinalIgnoreCase))
                IsoPathInput.Text = path;
        }
    }

    private void BackStepButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentStep > 1)
        {
            _currentStep--;
            UpdateStepUI();
        }
    }

    private void NextStepButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentStep == 1 && !IsLocalStep1Valid())
        {
            LocalStep1Error.IsVisible = true;
            return;
        }

        if (_currentStep < TotalSteps)
        {
            _currentStep++;
            UpdateStepUI();
            return;
        }

        string name = VmNameInput.Text?.Trim() ?? "";
        string iso = IsoPathInput.Text ?? "";
        int ramMb = (int)RamSlider.Value;
        int cores = (int)CoresSlider.Value;
        int diskGb = (int)DiskSlider.Value;
        string network = (NetworkModeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "NAT";
        bool useKvm = KvmCheckBox.IsChecked ?? true;

        if (_editingVm != null)
        {
            _editingVm.Name = name;
            _editingVm.IsoOrImage = iso;
            _editingVm.RamMb = ramMb;
            _editingVm.Cores = cores;
            _editingVm.DiskGb = diskGb;
            _editingVm.NetworkMode = network;
            _editingVm.EnableHardwareAccel = useKvm;
        }
        else
        {
            _localVms.Add(new VmConfig
            {
                Name = name,
                IsoOrImage = iso,
                RamMb = ramMb,
                Cores = cores,
                DiskGb = diskGb,
                NetworkMode = network,
                EnableHardwareAccel = useKvm,
                IsCloud = false
            });
        }

        ShowSection(DashboardSection.LocalVms);
    }

    private void UpdateStepUI()
    {
        Step1Panel.IsVisible = _currentStep == 1;
        Step2Panel.IsVisible = _currentStep == 2;
        Step3Panel.IsVisible = _currentStep == 3;
        Step4Panel.IsVisible = _currentStep == 4;

        StepIndicatorText.Text = $"{_currentStep} / {TotalSteps}";
        BackStepButton.IsEnabled = _currentStep > 1;

        if (_currentStep == 1)
        {
            StepSubtitle.Text = "Step 1: Basic Information";
            NextStepButton.Content = "→";
            NextStepButton.IsEnabled = IsLocalStep1Valid();
        }
        else if (_currentStep == 2)
        {
            StepSubtitle.Text = "Step 2: Hardware Allocation";
            NextStepButton.Content = "→";
            NextStepButton.IsEnabled = true;
        }
        else if (_currentStep == 3)
        {
            StepSubtitle.Text = "Step 3: Storage & Network";
            NextStepButton.Content = "→";
            NextStepButton.IsEnabled = true;
        }
        else if (_currentStep == 4)
        {
            StepSubtitle.Text = _editingVm != null ? "Step 4: Confirm & Save" : "Step 4: Confirm & Create";
            NextStepButton.Content = _editingVm != null ? "Save ✓" : "Confirm ✓";
            NextStepButton.IsEnabled = true;

            SummaryName.Text = string.IsNullOrWhiteSpace(VmNameInput.Text) ? "Not set" : VmNameInput.Text;
            SummaryIso.Text = string.IsNullOrWhiteSpace(IsoPathInput.Text) ? "Not set" : IsoPathInput.Text;
            SummaryRam.Text = $"{(int)RamSlider.Value} MB";
            SummaryCores.Text = $"{(int)CoresSlider.Value} Cores";
            SummaryDisk.Text = $"{(int)DiskSlider.Value} GB (qcow2)";
            SummaryNetwork.Text = (NetworkModeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "NAT";
            SummaryKvm.Text = (KvmCheckBox.IsChecked ?? false) ? "Enabled" : "Disabled";
        }
    }

    private void JonixVmTitle_Pressed(object? sender, PointerPressedEventArgs e)
    {
        _editingVm = null;
        _removingUserEmail = null;

        VmGridView.IsVisible = false;
        CreateVmForm.IsVisible = false;
        CreateCloudVmForm.IsVisible = false;
        DeleteConfirmOverlay.IsVisible = false;
        LoginRequiredOverlay.IsVisible = false;
        WelcomeText.IsVisible = true;
    }

    private void CloudForm_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && CreateCloudVmButton.IsEnabled)
            CreateCloudVmButton_Click(sender, e);
    }

    private void LocalForm_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && NextStepButton.IsEnabled)
            NextStepButton_Click(sender, e);
    }

    private void CancelLoginRequired_Click(object? sender, RoutedEventArgs e) => LoginRequiredOverlay.IsVisible = false;

    private void GoToMainWindowFromPopup_Click(object? sender, RoutedEventArgs e)
    {
        LoginRequiredOverlay.IsVisible = false;
        NavigateToLoginScreen();
    }

    private void NavigateToLoginScreen()
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window != null)
        {
            _isAddingUser = true;
            MainWindow.SavedHomePage = this;
            window.Content = MainWindow.StartScreenContent;
        }
    }

    private void LoginButtonClick(object? sender, RoutedEventArgs e)
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window == null) return;

        _isAddingUser = false;

        if (!string.IsNullOrWhiteSpace(MainWindow.CurrentUser))
        {
            _savedUsers.Clear();
            MainWindow.CurrentUser = null;
            _cloudVms.Clear();
            MainWindow.SavedHomePage = null;
        }
        else
        {
            MainWindow.SavedHomePage = this;
        }

        window.Content = MainWindow.StartScreenContent;
    }
}