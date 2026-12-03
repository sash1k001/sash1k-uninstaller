using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using Sash1k.Uninstaller.Core;

namespace Sash1k.Uninstaller;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly WindowsAppService appService = new();
    private readonly LeftoverService leftoverService = new();
    private readonly SettingsStore settingsStore;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<AppKind, AppListing> inventory = [];
    private UserSettings settings;
    private AppKind currentKind = AppKind.Desktop;
    private AppRow? selectedApp;
    private string searchText = "";
    private string statusText = "";
    private bool isSettingsPage;
    private bool isBusy;
    private bool uninstallInProgress;

    public MainWindow() : this(new SettingsStore())
    {
    }

    internal MainWindow(SettingsStore settingsStore)
    {
        this.settingsStore = settingsStore;
        settings = settingsStore.Load();
        Appearance.Apply(settings.IsDarkTheme);
        Apps = CreateView([]);
        InitializeComponent();
        DataContext = this;
        Loaded += MainWindow_Loaded;
        SourceInitialized += (_, _) => Appearance.ApplyCaption(this, IsDarkTheme);
        PreviewKeyDown += MainWindow_PreviewKeyDown;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ICollectionView Apps { get; private set; }
    public bool IsDesktopPage => !IsSettingsPage && currentKind == AppKind.Desktop;
    public bool IsWindowsPage => !IsSettingsPage && currentKind == AppKind.Windows;
    public bool IsSettingsPage => isSettingsPage;
    public bool IsDarkTheme => settings.IsDarkTheme;
    public bool IsBusy => isBusy;
    public string PageTitle => IsWindowsPage ? "Приложения Windows" : "Установленные программы";
    public bool CanRefresh => !IsBusy && !IsSettingsPage;
    public bool CanUninstall => CanRefresh && SelectedApp?.Model.CanUninstall == true;
    public string EmptyStateText => IsBusy ? "Загружаем список…" :
        string.IsNullOrWhiteSpace(SearchText) ? "В списке пока нет приложений." : "По этому запросу ничего не найдено.";

    public string UninstallHint => SelectedApp?.BlockReason ?? (AbsoluteCleanup
        ? "Найденные остатки будут удалены автоматически."
        : "Перед очисткой покажем, что найдено.");

    public string StatusText
    {
        get => statusText;
        private set
        {
            if (statusText == value)
                return;
            statusText = value;
            Notify();
        }
    }

    public bool AbsoluteCleanup
    {
        get => settings.AbsoluteCleanup;
        set
        {
            if (settings.AbsoluteCleanup == value)
                return;
            settings = settings with { AbsoluteCleanup = value };
            Notify();
            Notify(nameof(UninstallHint));
            SaveSettings();
        }
    }

    public AppRow? SelectedApp
    {
        get => selectedApp;
        set
        {
            if (ReferenceEquals(selectedApp, value))
                return;
            selectedApp = value;
            Notify();
            Notify(nameof(CanUninstall));
            Notify(nameof(UninstallHint));
        }
    }

    public string SearchText
    {
        get => searchText;
        set
        {
            if (searchText == value)
                return;
            searchText = value;
            Apps.Refresh();
            Notify();
            Notify(nameof(EmptyStateText));
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        await RefreshAsync();
    }

    private async void DesktopNavigation_Click(object sender, RoutedEventArgs e) =>
        await NavigateAsync(AppKind.Desktop);

    private async void WindowsNavigation_Click(object sender, RoutedEventArgs e) =>
        await NavigateAsync(AppKind.Windows);

    private void SettingsNavigation_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || IsSettingsPage)
            return;

        isSettingsPage = true;
        StatusText = "";
        NotifyPage();
    }

    private void LightTheme_Click(object sender, RoutedEventArgs e) => ChangeTheme(false);
    private void DarkTheme_Click(object sender, RoutedEventArgs e) => ChangeTheme(true);
    private async void RefreshApps_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && CanRefresh)
        {
            e.Handled = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
        else if (e.Key == Key.F5 && CanRefresh)
        {
            e.Handled = true;
            await RefreshAsync();
        }
    }

    private async Task NavigateAsync(AppKind kind)
    {
        if (IsBusy || (!IsSettingsPage && currentKind == kind))
            return;

        bool kindChanged = kind != currentKind;
        currentKind = kind;
        isSettingsPage = false;
        StatusText = "";
        if (kindChanged)
            SearchText = "";
        NotifyPage();

        if (inventory.TryGetValue(kind, out AppListing? listing) && listing.Warnings.Count == 0)
            ShowListing(listing, kindChanged ? null : SelectedApp?.Model.Id, selectFirst: true);
        else
        {
            ShowListing(new AppListing([], []), null, selectFirst: false);
            await RefreshAsync();
        }
    }

    private async Task RefreshAsync()
    {
        if (!CanRefresh)
            return;

        SetBusy(true);
        StatusText = "Обновляем список приложений…";
        try
        {
            AppListing listing = await LoadInventoryAsync(currentKind);
            ShowListing(listing, SelectedApp?.Model.Id, selectFirst: true);
            StatusText = string.Join(" ", listing.Warnings);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            StatusText = $"Не удалось обновить список. {exception.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task<AppListing> LoadInventoryAsync(AppKind kind)
    {
        AppListing listing = await appService.GetAppsAsync(kind, lifetime.Token);
        inventory[kind] = listing;
        return listing;
    }

    private void ShowListing(AppListing listing, string? selectedId, bool selectFirst)
    {
        Apps = CreateView(listing.Apps);
        Notify(nameof(Apps));
        SelectedApp = Apps.OfType<AppRow>().FirstOrDefault(row => row.Model.Id == selectedId)
            ?? (selectFirst ? Apps.OfType<AppRow>().FirstOrDefault() : null);
        Notify(nameof(EmptyStateText));
    }

    private ListCollectionView CreateView(IReadOnlyList<InstalledApp> apps) =>
        new(apps.Select(app => new AppRow(app)).ToList()) { Filter = MatchesSearch };

    private bool MatchesSearch(object item)
    {
        string query = SearchText.Trim();
        return item is AppRow row && (query.Length == 0 ||
            row.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase));
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUninstall || SelectedApp is not { Model: var app })
            return;

        bool automatic = AbsoluteCleanup;
        if (!ConfirmUninstall(app, automatic))
            return;

        uninstallInProgress = true;
        SetBusy(true);
        StatusText = $"Удаляем «{app.Name}»…";
        bool removed = false;
        try
        {
            UninstallResult result = await appService.UninstallAsync(app, lifetime.Token);
            if (result.RestartRequired || !result.Succeeded)
            {
                var listing = await LoadInventoryAsync(currentKind);
                ShowListing(listing, app.Id, selectFirst: false);
                StatusText = result.Message ?? (result.Cancelled ? "Удаление отменено." :
                    "Windows не подтвердила удаление приложения.");
                return;
            }

            removed = true;
            StatusText = "Ищем оставшиеся файлы, папки и записи реестра…";
            IReadOnlyList<InstalledApp>? remaining = await RefreshForCleanupAsync(app);
            if (remaining is null)
                return;

            IReadOnlyList<LeftoverItem> found = await Task.Run(() => leftoverService.Scan(app, remaining));
            if (found.Count == 0)
            {
                StatusText = $"«{app.Name}» удалено. Связанные остатки не найдены.";
                return;
            }

            IReadOnlyList<LeftoverItem> selected = found;
            if (!automatic)
            {
                StatusText = "Выберите, какие остатки удалить.";
                var review = new LeftoversWindow(app, found) { Owner = this };
                if (review.ShowDialog() != true)
                {
                    StatusText = $"«{app.Name}» удалено. Очистка пропущена.";
                    return;
                }

                selected = review.SelectedItems;
                StatusText = "Проверяем выбранные элементы…";
                remaining = await RefreshForCleanupAsync(app);
                if (remaining is null)
                    return;
            }

            StatusText = "Удаляем остатки…";
            CleanupResult cleanup = await Task.Run(() => leftoverService.Remove(app, selected, remaining));
            StatusText = $"«{app.Name}» удалено. Очищено элементов: {cleanup.Removed} из {selected.Count}.";
            if (cleanup.Failures.Count > 0)
                ShowCleanupFailures(cleanup);
        }
        catch (Exception exception)
        {
            StatusText = removed
                ? $"Приложение удалено, возникла ошибка при очистке. {exception.Message}"
                : $"Не удалось завершить удаление. {exception.Message}";
        }
        finally
        {
            uninstallInProgress = false;
            SetBusy(false);
        }
    }

    private async Task<IReadOnlyList<InstalledApp>?> RefreshForCleanupAsync(InstalledApp app)
    {
        AppListing[] lists = await Task.WhenAll(LoadInventoryAsync(AppKind.Desktop),
            LoadInventoryAsync(AppKind.Windows));
        var current = inventory[currentKind];
        ShowListing(current, app.Id, selectFirst: false);

        if (lists.Any(list => list.Warnings.Count > 0))
        {
            StatusText = "Приложение удалено. Очистка пропущена, потому что список приложений загружен не полностью.";
            return null;
        }

        InstalledApp[] remaining = lists.SelectMany(list => list.Apps).ToArray();
        if (remaining.Any(candidate => candidate.Kind == app.Kind && candidate.Id == app.Id))
        {
            StatusText = "Запись приложения осталась в Windows. Очистка пропущена.";
            return null;
        }

        return remaining;
    }

    private bool ConfirmUninstall(InstalledApp app, bool automatic)
    {
        string mode = automatic
            ? "После удаления найденные остатки будут удалены автоматически."
            : "После удаления вы сможете выбрать, какие остатки очистить.";
        return MessageBox.Show(this, $"Удалить «{app.Name}»?\n\n{mode}", "Удаление приложения",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private void ShowCleanupFailures(CleanupResult cleanup)
    {
        const int shownFailures = 6;
        string items = string.Join("\n\n", cleanup.Failures.Take(shownFailures)
            .Select(failure => $"{failure.Item.Location}\n{failure.Message}"));
        int additional = cleanup.Failures.Count - shownFailures;
        if (additional > 0)
            items += $"\n\nДругих ошибок: {additional}.";

        StatusText += $" Остались элементы с ошибками: {cleanup.Failures.Count}.";
        MessageBox.Show(this, items, "Не удалось удалить все выбранные элементы",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ChangeTheme(bool dark)
    {
        if (IsDarkTheme == dark)
            return;

        settings = settings with { IsDarkTheme = dark };
        Appearance.Apply(dark);
        Appearance.ApplyCaption(this, dark);
        Notify(nameof(IsDarkTheme));
        SaveSettings();
    }

    private void SaveSettings()
    {
        try
        {
            settingsStore.Save(settings);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Настройка применена до закрытия окна. Сохранить её не удалось.\n\n{exception.Message}",
                "Сохранение настроек", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void SetBusy(bool value)
    {
        isBusy = value;
        Notify(nameof(IsBusy));
        Notify(nameof(CanRefresh));
        Notify(nameof(CanUninstall));
        Notify(nameof(EmptyStateText));
    }

    private void NotifyPage()
    {
        Notify(nameof(IsSettingsPage));
        Notify(nameof(IsDesktopPage));
        Notify(nameof(IsWindowsPage));
        Notify(nameof(PageTitle));
        Notify(nameof(CanRefresh));
        Notify(nameof(CanUninstall));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (uninstallInProgress)
            e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        lifetime.Cancel();
        lifetime.Dispose();
        base.OnClosed(e);
    }

    private void Notify([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
