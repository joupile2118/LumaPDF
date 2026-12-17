using FeasibilityPoc.Services;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using WinRT.Interop;
using VirtualKey = Windows.System.VirtualKey;

namespace FeasibilityPoc;

/// <summary>
/// Application shell window hosting a WinUI 3 <see cref="TabView"/> integrated into the
/// custom Mica title bar. Multiple <see cref="MainWindow"/> instances coexist inside a single
/// Luma PDF process and combine under one taskbar button.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly AppOptions _startupOptions;
    private bool _isClosed;
    private bool _allowImmediateClose;
    private bool _isClosingPromptActive;
    private bool _isMovingTabToNewWindow;
    private readonly AccessibilitySettings _accessibilitySettings = new();
    private readonly UISettings _windowUiSettings = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _uiDispatcher;

    public MainWindow() : this(null, null, null, null, 0.0)
    {
    }

    public MainWindow(
        AppOptions? startupOptions,
        string? initialFilePath,
        MainWindow? cascadeFrom,
        int? restorePage = null,
        double restoreRatio = 0.0,
        PointInt32? tearOutCursorPoint = null)
    {
        _startupOptions = startupOptions ?? AppOptions.Empty;
        CurrentThemePreference = App.Current is App currentApp
            ? currentApp.GlobalThemePreference
            : ParseTheme(_startupOptions.Theme);
        CurrentMenuBarStandard = App.Current is App appForMenu
            ? appForMenu.GlobalMenuBarStandard
            : (_startupOptions.MenuBar?.ToLowerInvariant() is "apple" or "macos"
                ? MenuBarStandard.Apple
                : MenuBarStandard.Microsoft);

        InitializeComponent();
        _uiDispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

        ExtendsContentIntoTitleBar = true;
        // Standard (32 DIP) matches WinUI 3's 40 DIP TabView strip (identical to Windows 11 Notepad)
        // so caption button hover boxes never overhang into the MenuBar row below.
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        AppWindow.Changed += (_, _) => _uiDispatcher?.TryEnqueue(UpdateTitleBarDragRegion);
        SetTitleBar(CustomDragRegion);

        nint hwnd = WindowNative.GetWindowHandle(this);
        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");

        try
        {
            if (File.Exists(iconPath))
                AppWindow.SetIcon(iconPath);

            TaskbarIdentity.ApplyWindowIdentity(hwnd, iconPath);

            string pngIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png");
            if (File.Exists(pngIconPath))
                TitleBarBrandIcon.Source = new BitmapImage(new Uri(pngIconPath));
        }
        catch
        {
            // Icon loading must never block window startup.
        }

        DocumentTabs.TabItemsChanged += (_, _) => App.NotifyWorkspaceChanged();
        WindowRoot.Loaded += WindowRoot_Loaded;
        WindowRoot.SizeChanged += WindowRoot_SizeChanged;
        WindowRoot.ActualThemeChanged += (_, _) =>
        {
            ApplyTitleBarTheme();
            SyncAllTabsTheme();
        };
        WindowRoot.PreviewKeyDown += WindowRoot_PreviewKeyDown;
        WindowRoot.KeyDown += WindowRoot_KeyDown;
        WindowRoot.LosingFocus += WindowRoot_LosingFocus;
        Activated += MainWindow_Activated;
        AppWindow.Closing += AppWindow_Closing;
        Closed += MainWindow_Closed;
        try
        {
            _windowUiSettings.ColorValuesChanged += MainWindow_ColorValuesChanged;
        }
        catch
        {
            // ColorValuesChanged is best-effort on desktop shell environments.
        }

        ApplyWindowTheme();
        SetInitialWindowSize(cascadeFrom, tearOutCursorPoint);

        string? startFile = string.IsNullOrWhiteSpace(initialFilePath) ? _startupOptions.FilePath : initialFilePath;
        CreateTab(_startupOptions, filePath: startFile, select: true, restorePage: restorePage, restoreRatio: restoreRatio);
    }

    public ReaderThemePreference CurrentThemePreference { get; private set; }
    public MenuBarStandard CurrentMenuBarStandard { get; private set; }
    public bool IsClosed => _isClosed;
    public bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
    public bool CanMinimize => !IsFullScreen && AppWindow.Presenter is OverlappedPresenter;
    public bool IsEffectiveDarkTheme => CurrentThemePreference switch
    {
        ReaderThemePreference.Dark => true,
        ReaderThemePreference.Light => false,
        _ => WindowRoot.IsLoaded
            ? WindowRoot.ActualTheme == ElementTheme.Dark
            : IsSystemThemeDark()
    };

    public void BringToFront()
    {
        if (_isClosed) return;
        try
        {
            Activate();
            TaskbarIdentity.BringWindowToFront(WindowNative.GetWindowHandle(this));
        }
        catch
        {
            // Ignore transient window focus errors.
        }
    }

    public void MinimizeWindow()
    {
        if (_isClosed || IsFullScreen) return;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.Minimize();
    }

    public void ToggleFullScreen() => SetFullScreen(!IsFullScreen);

    public void SetFullScreen(bool fullScreen)
    {
        if (_isClosed || fullScreen == IsFullScreen)
            return;

        if (fullScreen)
        {
            SetTitleBar(null);
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            ExitFullScreenTabButton.Visibility = Visibility.Visible;
            UpdateTitleBarDragRegion();
        }
        else
        {
            ExitFullScreenTabButton.Visibility = Visibility.Collapsed;
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
            SetTitleBar(CustomDragRegion);
            UpdateTitleBarDragRegion();
            ApplyTitleBarTheme();
        }

        if (GetSelectedPage() is MainPage page)
        {
            page.OnTabActivated();
            page.EnsureReaderFocus();
        }
    }

    public void SetThemePreference(ReaderThemePreference preference)
    {
        if (_isClosed || CurrentThemePreference == preference)
            return;
        CurrentThemePreference = preference;
        ApplyWindowTheme();
    }

    public void SetMenuBarStandard(MenuBarStandard standard)
    {
        if (_isClosed || CurrentMenuBarStandard == standard)
            return;
        CurrentMenuBarStandard = standard;
        SyncAllTabsMenuBarStandard();
    }

    public void CycleThemePreference()
    {
        if (Application.Current is App app)
        {
            app.CycleGlobalThemePreference();
            return;
        }

        bool systemDark = IsSystemThemeDark();
        ReaderThemePreference next = CurrentThemePreference switch
        {
            ReaderThemePreference.System => systemDark ? ReaderThemePreference.Light : ReaderThemePreference.Dark,
            ReaderThemePreference.Light => systemDark ? ReaderThemePreference.Dark : ReaderThemePreference.System,
            ReaderThemePreference.Dark => systemDark ? ReaderThemePreference.System : ReaderThemePreference.Light,
            _ => ReaderThemePreference.System
        };
        SetThemePreference(next);
    }

    private void WindowRoot_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateTitleBarDragRegion();
        ApplyTitleBarTheme();
        SyncAllTabsTheme();
        SyncAllTabsMenuBarStandard();
    }

    private void WindowRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTitleBarDragRegion();
    }

    public async Task<bool> RequestCloseWindowWithConfirmationAsync()
    {
        if (_isClosed) return true;

        bool anyDirty = DocumentTabs.TabItems
            .OfType<TabViewItem>()
            .Any(t => t.Content is MainPage page && page.HasUnsavedChanges);

        if (anyDirty)
        {
            BringToFront();
            if (_isClosingPromptActive)
                return false;

            _isClosingPromptActive = true;
            try
            {
                foreach (object item in DocumentTabs.TabItems.ToArray())
                {
                    if (item is TabViewItem tab && tab.Content is MainPage page && page.HasUnsavedChanges)
                    {
                        DocumentTabs.SelectedItem = tab;
                        if (!await page.ConfirmCanCloseAsync())
                            return false;
                    }
                }
            }
            finally
            {
                _isClosingPromptActive = false;
            }
        }

        _allowImmediateClose = true;
        Close();
        return true;
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowImmediateClose || _isClosed) return;

        bool anyDirty = DocumentTabs.TabItems
            .OfType<TabViewItem>()
            .Any(t => t.Content is MainPage page && page.HasUnsavedChanges);
        if (!anyDirty) return;

        args.Cancel = true;
        if (_isClosingPromptActive) return;
        _isClosingPromptActive = true;
        try
        {
            BringToFront();
            foreach (object item in DocumentTabs.TabItems.ToArray())
            {
                if (item is TabViewItem tab && tab.Content is MainPage page && page.HasUnsavedChanges)
                {
                    DocumentTabs.SelectedItem = tab;
                    if (!await page.ConfirmCanCloseAsync())
                        return;
                }
            }

            _allowImmediateClose = true;
            Close();
        }
        finally
        {
            _isClosingPromptActive = false;
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        if (_isClosed) return;
        _isClosed = true;
        try
        {
            _windowUiSettings.ColorValuesChanged -= MainWindow_ColorValuesChanged;
        }
        catch
        {
            // Ignore cleanup errors on shutdown.
        }

        foreach (object item in DocumentTabs.TabItems.ToArray())
        {
            if (item is TabViewItem tab && tab.Content is MainPage page)
            {
                UnhookPage(page);
                tab.Content = null;
                page.DisposeTab();
            }
        }
        DocumentTabs.TabItems.Clear();

        if (Application.Current is App app)
            app.UnregisterWindow(this);
    }

    private void UpdateTitleBarDragRegion()
    {
        if (_isClosed) return;

        if (IsFullScreen)
        {
            CustomDragRegion.MinWidth = 16;
            return;
        }

        double scale = WindowRoot.XamlRoot?.RasterizationScale
            ?? (GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0);
        double rightInset = AppWindow.TitleBar.RightInset / Math.Max(1.0, scale);
        CustomDragRegion.MinWidth = Math.Max(148, rightInset + 24);
    }

    private void ApplyWindowTheme()
    {
        WindowRoot.RequestedTheme = CurrentThemePreference switch
        {
            ReaderThemePreference.Light => ElementTheme.Light,
            ReaderThemePreference.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        ApplyTitleBarTheme();
        SyncAllTabsTheme();
    }

    private void SyncAllTabsTheme()
    {
        if (_isClosed) return;
        bool effectiveDark = IsEffectiveDarkTheme;
        foreach (object item in DocumentTabs.TabItems)
        {
            if (item is TabViewItem { Content: MainPage page })
                page.SyncThemeChrome(CurrentThemePreference, effectiveDark);
        }
    }

    private void SyncAllTabsMenuBarStandard()
    {
        if (_isClosed) return;
        foreach (object item in DocumentTabs.TabItems)
        {
            if (item is TabViewItem { Content: MainPage page })
                page.SyncMenuBarStandard(CurrentMenuBarStandard);
        }
    }

    private void ExitFullScreenTabButton_Click(object sender, RoutedEventArgs e)
        => SetFullScreen(false);

    // ---------------------------------------------------------------------
    // Tab & cross-window management
    // ---------------------------------------------------------------------

    private MainPage? GetSelectedPage()
        => DocumentTabs.SelectedItem is TabViewItem { Content: MainPage page } ? page : null;

    public int TabCount => DocumentTabs.TabItems.Count;

    public void CreateNewEmptyTab() => CreateTab(null, filePath: null, select: true);

    public void SelectNextTab() => CycleSelectedTab(+1);

    public void SelectPreviousTab() => CycleSelectedTab(-1);

    public void SelectTabAt(int index)
    {
        if (index >= 0 && index < DocumentTabs.TabItems.Count)
            DocumentTabs.SelectedIndex = index;
    }

    public IReadOnlyList<(int Index, MainPage Page, bool IsSelected)> GetOpenTabEntries()
    {
        var list = new List<(int, MainPage, bool)>(DocumentTabs.TabItems.Count);
        MainPage? selected = GetSelectedPage();
        for (int i = 0; i < DocumentTabs.TabItems.Count; i++)
        {
            if (DocumentTabs.TabItems[i] is TabViewItem { Content: MainPage page })
                list.Add((i, page, ReferenceEquals(page, selected)));
        }
        return list;
    }

    public void ActivateAndSelectPage(MainPage targetPage)
    {
        if (_isClosed) return;
        TabViewItem? tab = FindTabForPage(targetPage);
        if (tab is not null && !ReferenceEquals(DocumentTabs.SelectedItem, tab))
            DocumentTabs.SelectedItem = tab;

        BringToFront();
        DispatcherQueue.TryEnqueue(targetPage.EnsureReaderFocus);
    }

    public bool TryActivateDocumentByPath(string fullPath)
    {
        if (_isClosed) return false;
        TabViewItem? existing = FindTabByFilePath(fullPath);
        if (existing is null)
            return false;

        DocumentTabs.SelectedItem = existing;
        BringToFront();
        if (existing.Content is MainPage page)
            DispatcherQueue.TryEnqueue(page.EnsureReaderFocus);
        return true;
    }

    public async Task OpenExternalFilesAndActivateAsync(IReadOnlyList<string> filePaths)
    {
        if (_isClosed || filePaths.Count == 0)
            return;

        BringToFront();
        await OpenFilesInTabsAsync(GetSelectedPage(), filePaths);
    }

    public async Task MoveTabToNewWindowAsync(MainPage page, PointInt32? tearOutCursorPoint = null)
    {
        if (_isClosed || _isMovingTabToNewWindow || TabCount <= 1)
            return;

        _isMovingTabToNewWindow = true;
        try
        {
            TabViewItem? tab = FindTabForPage(page);
            if (tab is null)
                return;

            if (page.HasUnsavedChanges)
            {
                DocumentTabs.SelectedItem = tab;
                if (!await page.ConfirmCanCloseAsync())
                    return;
            }

            int index = DocumentTabs.TabItems.IndexOf(tab);
            if (index < 0 || TabCount <= 1)
                return;

            string? filePath = page.CurrentFilePath;
            (int currentPage, double currentRatio) = page.CaptureNavigationSnapshot();

            bool wasSelected = ReferenceEquals(DocumentTabs.SelectedItem, tab);
            if (wasSelected)
            {
                int nextIndex = index + 1 < DocumentTabs.TabItems.Count ? index + 1 : index - 1;
                DocumentTabs.SelectedIndex = nextIndex;
            }

            DocumentTabs.TabItems.Remove(tab);
            UnhookPage(page);
            tab.Content = null;
            page.DisposeTab();
            UpdateWindowTitleFromSelectedTab();
            App.NotifyWorkspaceChanged();

            App.CurrentApp.CreateAndActivateWindow(
                options: null,
                initialFilePath: filePath,
                cascadeFrom: this,
                restorePage: filePath is not null ? currentPage : null,
                restoreRatio: currentRatio,
                tearOutCursorPoint: tearOutCursorPoint);
        }
        finally
        {
            _isMovingTabToNewWindow = false;
        }
    }

    private void DocumentTabs_TabDroppedOutside(TabView sender, TabViewTabDroppedOutsideEventArgs args)
    {
        if (_isClosed || _isMovingTabToNewWindow || TabCount <= 1)
            return;

        PointInt32? cursorPoint = TryGetCursorScreenPoint();
        TabViewItem? tab = args.Tab ?? args.Item as TabViewItem;
        if (tab?.Content is MainPage page)
            _ = MoveTabToNewWindowAsync(page, cursorPoint);
    }

    private static PointInt32? TryGetCursorScreenPoint()
        => GetCursorPos(out NativePoint pt) ? new PointInt32(pt.X, pt.Y) : null;

    public bool CanCloseTabsToRightFor(MainPage page)
    {
        TabViewItem? tab = FindTabForPage(page);
        if (tab is null) return false;
        int idx = DocumentTabs.TabItems.IndexOf(tab);
        return idx >= 0 && idx < DocumentTabs.TabItems.Count - 1;
    }

    public void CloseOtherTabsFor(MainPage page)
    {
        if (FindTabForPage(page) is TabViewItem tab)
            _ = CloseOtherTabsAsync(tab);
    }

    public void CloseTabsToRightFor(MainPage page)
    {
        if (FindTabForPage(page) is TabViewItem tab)
            _ = CloseTabsToRightAsync(tab);
    }

    private TabViewItem CreateTab(
        AppOptions? startupOptions,
        string? filePath,
        bool select,
        int? restorePage = null,
        double restoreRatio = 0.0)
    {
        var page = new MainPage(this, startupOptions, filePath, restorePage, restoreRatio);
        page.TabMetadataChanged += OnPageTabMetadataChanged;
        page.OpenFilesRequested += OnPageOpenFilesRequestedAsync;
        page.CloseTabRequested += OnPageCloseTabRequested;
        page.SyncThemeChrome(CurrentThemePreference, IsEffectiveDarkTheme);
        page.SyncMenuBarStandard(CurrentMenuBarStandard);

        var tab = new TabViewItem
        {
            Header = page.TabTitle,
            IconSource = CreateTabIcon(page.HasDocument),
            Content = page
        };
        if (!string.IsNullOrEmpty(page.TabToolTip))
            ToolTipService.SetToolTip(tab, page.TabToolTip);
        tab.ContextFlyout = BuildTabContextMenu(tab);

        DocumentTabs.TabItems.Add(tab);
        if (select)
            DocumentTabs.SelectedItem = tab;

        UpdateWindowTitleFromSelectedTab();
        App.NotifyWorkspaceChanged();
        return tab;
    }

    private static FontIconSource CreateTabIcon(bool hasDocument) => new()
    {
        Glyph = hasDocument ? "\uE8A5" : "\uE7C3"
    };

    private MenuFlyout BuildTabContextMenu(TabViewItem tab)
    {
        var newTabItem = new MenuFlyoutItem
        {
            Text = "新建标签页",
            Icon = new FontIcon { Glyph = "\uE710" },
            KeyboardAcceleratorTextOverride = "Ctrl+T"
        };
        newTabItem.Click += (_, _) => CreateTab(null, filePath: null, select: true);

        var newWindowItem = new MenuFlyoutItem
        {
            Text = "新建窗口",
            Icon = new FontIcon { Glyph = "\uE8A7" },
            KeyboardAcceleratorTextOverride = "Ctrl+N"
        };
        newWindowItem.Click += (_, _) => App.CurrentApp.CreateAndActivateWindow(cascadeFrom: this);

        var moveToWindowItem = new MenuFlyoutItem
        {
            Text = "将标签页移到新窗口",
            Icon = new FontIcon { Glyph = "\uE8B4" }
        };
        moveToWindowItem.Click += (_, _) =>
        {
            if (tab.Content is MainPage p)
                _ = MoveTabToNewWindowAsync(p);
        };

        var revealItem = new MenuFlyoutItem
        {
            Text = "在文件资源管理器中显示",
            Icon = new FontIcon { Glyph = "\uEC50" }
        };
        revealItem.Click += (_, _) =>
        {
            if (tab.Content is MainPage p)
                p.RevealCurrentDocumentInExplorer();
        };

        var closeTabItem = new MenuFlyoutItem
        {
            Text = "关闭标签页",
            Icon = new FontIcon { Glyph = "\uE711" },
            KeyboardAcceleratorTextOverride = "Ctrl+W"
        };
        closeTabItem.Click += (_, _) => _ = CloseTabAsync(tab);

        var closeOthersItem = new MenuFlyoutItem { Text = "关闭其他标签页" };
        closeOthersItem.Click += (_, _) => _ = CloseOtherTabsAsync(tab);

        var closeRightItem = new MenuFlyoutItem { Text = "关闭右侧标签页" };
        closeRightItem.Click += (_, _) => _ = CloseTabsToRightAsync(tab);

        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            int idx = DocumentTabs.TabItems.IndexOf(tab);
            bool hasDoc = tab.Content is MainPage { HasDocument: true };
            revealItem.IsEnabled = hasDoc;
            moveToWindowItem.IsEnabled = DocumentTabs.TabItems.Count > 1;
            closeOthersItem.IsEnabled = DocumentTabs.TabItems.Count > 1;
            closeRightItem.IsEnabled = idx >= 0 && idx < DocumentTabs.TabItems.Count - 1;
        };

        menu.Items.Add(newTabItem);
        menu.Items.Add(newWindowItem);
        menu.Items.Add(moveToWindowItem);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(revealItem);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(closeTabItem);
        menu.Items.Add(closeOthersItem);
        menu.Items.Add(closeRightItem);
        MainPage.AttachMenuAcceleratorHints(menu.Items);
        return menu;
    }

    private void OnPageTabMetadataChanged(MainPage page)
    {
        foreach (object item in DocumentTabs.TabItems)
        {
            if (item is TabViewItem tab && ReferenceEquals(tab.Content, page))
            {
                tab.Header = page.TabTitle;
                tab.IconSource = CreateTabIcon(page.HasDocument);
                ToolTipService.SetToolTip(tab, string.IsNullOrEmpty(page.TabToolTip) ? null : page.TabToolTip);
                break;
            }
        }
        UpdateWindowTitleFromSelectedTab();
        App.NotifyWorkspaceChanged();
    }

    private Task OnPageOpenFilesRequestedAsync(MainPage initiator, IReadOnlyList<string> filePaths)
        => OpenFilesInTabsAsync(initiator, filePaths);

    private void OnPageCloseTabRequested(MainPage page)
    {
        foreach (object item in DocumentTabs.TabItems)
        {
            if (item is TabViewItem tab && ReferenceEquals(tab.Content, page))
            {
                _ = CloseTabAsync(tab);
                break;
            }
        }
    }

    private async Task OpenFilesInTabsAsync(MainPage? initiator, IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0) return;

        MainPage? reusableEmptyPage = initiator is not null && !initiator.HasDocument
            ? initiator
            : GetSelectedPage() is { HasDocument: false } selectedEmpty
                ? selectedEmpty
                : null;

        TabViewItem? lastTargetTab = null;
        MainWindow? lastCrossWindowActivated = null;

        foreach (string rawPath in filePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string fullPath;
            try { fullPath = Path.GetFullPath(rawPath); }
            catch { continue; }
            if (!File.Exists(fullPath)) continue;

            // Check if already open in this window or any other Luma PDF window
            TabViewItem? existingLocal = FindTabByFilePath(fullPath);
            if (existingLocal is not null)
            {
                lastTargetTab = existingLocal;
                continue;
            }

            if (Application.Current is App app && app.TryActivateExistingDocument(fullPath, out MainWindow? otherWindow))
            {
                lastCrossWindowActivated = otherWindow;
                continue;
            }

            if (reusableEmptyPage is not null)
            {
                MainPage targetPage = reusableEmptyPage;
                reusableEmptyPage = null;
                lastTargetTab = FindTabForPage(targetPage);
                if (lastTargetTab is not null)
                    DocumentTabs.SelectedItem = lastTargetTab;
                await targetPage.OpenFileFromShellAsync(fullPath);
            }
            else
            {
                lastTargetTab = CreateTab(null, fullPath, select: true);
            }
        }

        if (lastTargetTab is not null)
        {
            DocumentTabs.SelectedItem = lastTargetTab;
            BringToFront();
        }
        else if (lastCrossWindowActivated is not null)
        {
            lastCrossWindowActivated.BringToFront();
        }

        App.NotifyWorkspaceChanged();
    }

    private TabViewItem? FindTabForPage(MainPage target)
    {
        foreach (object item in DocumentTabs.TabItems)
        {
            if (item is TabViewItem tab && ReferenceEquals(tab.Content, target))
                return tab;
        }
        return null;
    }

    private TabViewItem? FindTabByFilePath(string fullPath)
    {
        foreach (object item in DocumentTabs.TabItems)
        {
            if (item is TabViewItem { Content: MainPage { CurrentFilePath: string openPath } } tab &&
                string.Equals(Path.GetFullPath(openPath), fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return tab;
            }
        }
        return null;
    }

    private async Task<bool> CloseTabAsync(TabViewItem tab)
    {
        if (tab.Content is not MainPage page)
            return true;

        // If this is the sole remaining tab in this window:
        // - If multiple windows are open and the tab is already empty (or closing the last tab), close this window if other windows exist,
        //   or reset to empty state when this is the sole window (unless multiple windows exist where closing the last tab closes the secondary window).
        if (DocumentTabs.TabItems.Count <= 1)
        {
            if (App.OpenWindows.Count > 1)
            {
                if (page.HasUnsavedChanges && !await page.ConfirmCanCloseAsync())
                    return false;
                _allowImmediateClose = true;
                Close();
                return true;
            }

            if (page.HasDocument)
                return await page.CloseDocumentToEmptyStateAsync();
            return true;
        }

        if (page.HasUnsavedChanges)
        {
            DocumentTabs.SelectedItem = tab;
            if (!await page.ConfirmCanCloseAsync())
                return false;
        }

        int index = DocumentTabs.TabItems.IndexOf(tab);
        if (index < 0) return true;

        bool wasSelected = ReferenceEquals(DocumentTabs.SelectedItem, tab);
        if (wasSelected)
        {
            int nextIndex = index + 1 < DocumentTabs.TabItems.Count ? index + 1 : index - 1;
            DocumentTabs.SelectedIndex = nextIndex;
        }

        DocumentTabs.TabItems.Remove(tab);
        UnhookPage(page);
        tab.Content = null;
        page.DisposeTab();
        UpdateWindowTitleFromSelectedTab();
        App.NotifyWorkspaceChanged();
        return true;
    }

    private async Task CloseOtherTabsAsync(TabViewItem keepTab)
    {
        foreach (object item in DocumentTabs.TabItems.ToArray())
        {
            if (item is TabViewItem tab && !ReferenceEquals(tab, keepTab))
            {
                if (!await CloseTabAsync(tab))
                    break;
            }
        }
        if (DocumentTabs.TabItems.Contains(keepTab))
            DocumentTabs.SelectedItem = keepTab;
    }

    private async Task CloseTabsToRightAsync(TabViewItem pivotTab)
    {
        int pivotIndex = DocumentTabs.TabItems.IndexOf(pivotTab);
        if (pivotIndex < 0) return;

        for (int i = DocumentTabs.TabItems.Count - 1; i > pivotIndex; i--)
        {
            if (DocumentTabs.TabItems[i] is TabViewItem tab)
            {
                if (!await CloseTabAsync(tab))
                    break;
            }
        }
    }

    private void UnhookPage(MainPage page)
    {
        page.TabMetadataChanged -= OnPageTabMetadataChanged;
        page.OpenFilesRequested -= OnPageOpenFilesRequestedAsync;
        page.CloseTabRequested -= OnPageCloseTabRequested;
    }

    private void CycleSelectedTab(int delta)
    {
        int count = DocumentTabs.TabItems.Count;
        if (count <= 1) return;

        int current = DocumentTabs.SelectedIndex;
        if (current < 0) current = 0;
        int next = ((current + delta) % count + count) % count;
        DocumentTabs.SelectedIndex = next;
    }

    private void UpdateWindowTitleFromSelectedTab()
    {
        if (GetSelectedPage() is MainPage page && page.HasDocument)
        {
            Title = $"{page.TabTitle} — Luma PDF";
            AppWindow.Title = Title;
        }
        else
        {
            Title = "Luma PDF";
            AppWindow.Title = Title;
        }
    }

    private void DocumentTabs_AddTabButtonClick(TabView sender, object args)
        => CreateTab(null, filePath: null, select: true);

    private void DocumentTabs_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
        => _ = CloseTabAsync(args.Tab);

    private void DocumentTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        foreach (object removed in e.RemovedItems)
        {
            if (removed is TabViewItem { Content: MainPage oldPage })
                oldPage.OnTabDeactivated();
        }

        foreach (object added in e.AddedItems)
        {
            if (added is TabViewItem { Content: MainPage newPage })
                newPage.OnTabActivated();
        }

        UpdateWindowTitleFromSelectedTab();
        App.NotifyWorkspaceChanged();
    }

    // ---------------------------------------------------------------------
    // Global tab, window & fullscreen keyboard shortcuts + drag-and-drop
    // ---------------------------------------------------------------------

    private void MainWindow_Activated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        if (_isClosed || args.WindowActivationState == Microsoft.UI.Xaml.WindowActivationState.Deactivated)
            return;

        if (Application.Current is App app)
            app.NotifyWindowActivated(this);

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || WindowRoot.XamlRoot is null) return;
            if (FocusManager.GetFocusedElement(WindowRoot.XamlRoot) is null)
                GetSelectedPage()?.EnsureReaderFocus();
        });
    }

    private void WindowRoot_LosingFocus(UIElement sender, LosingFocusEventArgs args)
    {
        if (_isClosed || args.NewFocusedElement is not null)
            return;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || WindowRoot.XamlRoot is null) return;
            if (FocusManager.GetFocusedElement(WindowRoot.XamlRoot) is null)
                GetSelectedPage()?.EnsureReaderFocus();
        });
    }

    private static bool IsModifierDown(VirtualKey key)
        => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0 ||
           (GetKeyState((int)key) & 0x8000) != 0;

    private static VirtualKey ResolveShortcutKey(KeyRoutedEventArgs e)
        => e.Key == (VirtualKey)229 && e.OriginalKey != VirtualKey.None ? e.OriginalKey : e.Key;

    private void WindowRoot_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled) return;

        VirtualKey key = ResolveShortcutKey(e);
        bool ctrl = IsModifierDown(VirtualKey.Control);
        bool alt = IsModifierDown(VirtualKey.Menu);
        bool shift = IsModifierDown(VirtualKey.Shift);

        // Switch tabs: Ctrl+Tab / Ctrl+Shift+Tab and Ctrl+PageUp / Ctrl+PageDown
        if (ctrl && !alt && key == VirtualKey.Tab)
        {
            e.Handled = true;
            CycleSelectedTab(shift ? -1 : +1);
            return;
        }
        if (ctrl && !alt && !shift && key is VirtualKey.PageDown or VirtualKey.PageUp)
        {
            e.Handled = true;
            CycleSelectedTab(key == VirtualKey.PageDown ? +1 : -1);
            return;
        }

        // New window: Ctrl+N
        if (ctrl && !alt && !shift && key == VirtualKey.N)
        {
            e.Handled = true;
            App.CurrentApp.CreateAndActivateWindow(cascadeFrom: this);
            return;
        }

        // New empty tab: Ctrl+T
        if (ctrl && !alt && !shift && key == VirtualKey.T)
        {
            e.Handled = true;
            CreateTab(null, filePath: null, select: true);
            return;
        }

        // Close active window: Ctrl+Shift+W
        if (ctrl && !alt && shift && key == VirtualKey.W)
        {
            e.Handled = true;
            Close();
            return;
        }

        // Close active tab: Ctrl+W / Ctrl+F4
        if (ctrl && !alt && !shift && key is VirtualKey.W or VirtualKey.F4)
        {
            if (DocumentTabs.SelectedItem is TabViewItem selectedTab)
            {
                e.Handled = true;
                _ = CloseTabAsync(selectedTab);
            }
            return;
        }

        // Fullscreen toggle (tab bar stays visible): F11 / Ctrl+Alt+F
        if ((key == VirtualKey.F11 && !ctrl && !alt && !shift) ||
            (ctrl && alt && !shift && key == VirtualKey.F))
        {
            e.Handled = true;
            ToggleFullScreen();
            return;
        }

        // Forward all reader & document shortcuts directly to the active tab page even when
        // focus is currently on TabViewItem headers, titlebar buttons, or Page root.
        GetSelectedPage()?.RoutePreviewKeyDown(e);
    }

    private void WindowRoot_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!e.Handled && e.Key == VirtualKey.Escape && IsFullScreen)
        {
            e.Handled = true;
            SetFullScreen(false);
        }
    }

    private void WindowRoot_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is not null)
        {
            e.DragUIOverride.Caption = "在新标签页中打开 PDF";
            e.DragUIOverride.IsCaptionVisible = true;
        }
        e.Handled = true;
    }

    private async void WindowRoot_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        try
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            var pdfPaths = items
                .OfType<StorageFile>()
                .Select(f => f.Path)
                .Where(p => !string.IsNullOrWhiteSpace(p) &&
                            p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (pdfPaths.Length > 0)
                await OpenFilesInTabsAsync(GetSelectedPage(), pdfPaths);
        }
        catch
        {
            // Ignore malformed external drop payloads.
        }
    }

    // ---------------------------------------------------------------------
    // Window chrome helpers
    // ---------------------------------------------------------------------

    private static ReaderThemePreference ParseTheme(string? theme) => theme?.ToLowerInvariant() switch
    {
        "light" => ReaderThemePreference.Light,
        "dark" => ReaderThemePreference.Dark,
        _ => ReaderThemePreference.System
    };

    private void SetInitialWindowSize(MainWindow? cascadeFrom, PointInt32? tearOutCursorPoint = null)
    {
        nint hwnd = WindowNative.GetWindowHandle(this);
        double scale = GetDpiForWindow(hwnd) / 96.0;

        if (tearOutCursorPoint is PointInt32 cursorPt)
        {
            RectInt32 tearWork = DisplayArea.GetFromPoint(cursorPt, DisplayAreaFallback.Nearest).WorkArea;
            int tearWidth = Math.Min((int)(1280 * scale), tearWork.Width - 24);
            int tearHeight = Math.Min((int)(840 * scale), tearWork.Height - 24);
            if (cascadeFrom is { IsClosed: false, IsFullScreen: false })
            {
                SizeInt32 prevSize = cascadeFrom.AppWindow.Size;
                if (prevSize.Width > 320 && prevSize.Height > 240)
                {
                    tearWidth = Math.Min(prevSize.Width, tearWork.Width);
                    tearHeight = Math.Min(prevSize.Height, tearWork.Height);
                }
            }

            int tearX = cursorPt.X - Math.Min((int)Math.Round(120 * scale), tearWidth / 4);
            int tearY = cursorPt.Y - (int)Math.Round(20 * scale);
            tearX = Math.Clamp(tearX, tearWork.X, Math.Max(tearWork.X, tearWork.X + tearWork.Width - tearWidth));
            tearY = Math.Clamp(tearY, tearWork.Y, Math.Max(tearWork.Y, tearWork.Y + tearWork.Height - tearHeight));
            AppWindow.MoveAndResize(new RectInt32(tearX, tearY, tearWidth, tearHeight));
            return;
        }

        Microsoft.UI.WindowId referenceId = cascadeFrom is { IsClosed: false } ? cascadeFrom.AppWindow.Id : AppWindow.Id;
        DisplayArea display = DisplayArea.GetFromWindowId(referenceId, DisplayAreaFallback.Primary);
        RectInt32 work = display.WorkArea;
        int width = Math.Min((int)(1280 * scale), work.Width - 24);
        int height = Math.Min((int)(840 * scale), work.Height - 24);

        int x = work.X + (work.Width - width) / 2;
        int y = work.Y + (work.Height - height) / 2;

        if (cascadeFrom is { IsClosed: false, IsFullScreen: false })
        {
            int step = Math.Max(24, (int)Math.Round(28 * scale));
            PointInt32 prevPos = cascadeFrom.AppWindow.Position;
            SizeInt32 prevSize = cascadeFrom.AppWindow.Size;

            if (prevSize.Width > 320 && prevSize.Width <= work.Width &&
                prevSize.Height > 240 && prevSize.Height <= work.Height)
            {
                width = prevSize.Width;
                height = prevSize.Height;
            }

            x = prevPos.X + step;
            y = prevPos.Y + step;

            if (x + width > work.X + work.Width - 12 || y + height > work.Y + work.Height - 12)
            {
                x = work.X + Math.Max(24, step);
                y = work.Y + Math.Max(24, step);
            }
        }

        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    private static bool IsSystemThemeDark()
    {
        try
        {
            var uiSettings = new UISettings();
            Color bg = uiSettings.GetColorValue(UIColorType.Background);
            return bg.R < 128 && bg.G < 128 && bg.B < 128;
        }
        catch
        {
            return Application.Current.RequestedTheme == ApplicationTheme.Dark;
        }
    }

    private void MainWindow_ColorValuesChanged(UISettings sender, object args)
    {
        _uiDispatcher?.TryEnqueue(() =>
        {
            if (_isClosed) return;
            ApplyTitleBarTheme();
            SyncAllTabsTheme();
        });
    }

    private bool IsHighContrastActive()
    {
        try
        {
            return _accessibilitySettings.HighContrast;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyTitleBarTheme()
    {
        AppWindowTitleBar highContrastBar = AppWindow.TitleBar;
        if (IsHighContrastActive())
        {
            try
            {
                Color hcFg = _windowUiSettings.UIElementColor(UIElementType.WindowText);
                Color hcInactiveFg = _windowUiSettings.UIElementColor(UIElementType.GrayText);
                Color hcHighlightBg = _windowUiSettings.UIElementColor(UIElementType.Highlight);
                Color hcHighlightFg = _windowUiSettings.UIElementColor(UIElementType.HighlightText);
                highContrastBar.ButtonForegroundColor = hcFg;
                highContrastBar.ButtonInactiveForegroundColor = hcInactiveFg;
                highContrastBar.ButtonBackgroundColor = Colors.Transparent;
                highContrastBar.ButtonInactiveBackgroundColor = Colors.Transparent;
                highContrastBar.ButtonHoverBackgroundColor = hcHighlightBg;
                highContrastBar.ButtonPressedBackgroundColor = hcHighlightBg;
                highContrastBar.ButtonHoverForegroundColor = hcHighlightFg;
                highContrastBar.ButtonPressedForegroundColor = hcHighlightFg;
                return;
            }
            catch
            {
                // Fall back to the regular light/dark title bar colors below.
            }
        }

        bool dark = IsEffectiveDarkTheme;
        AppWindowTitleBar bar = AppWindow.TitleBar;
        Color foreground = dark ? Color.FromArgb(255, 245, 245, 248) : Color.FromArgb(255, 28, 28, 32);
        bar.ButtonForegroundColor = foreground;
        bar.ButtonInactiveForegroundColor = dark
            ? Color.FromArgb(255, 132, 132, 140)
            : Color.FromArgb(255, 140, 140, 148);
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonHoverBackgroundColor = dark
            ? Color.FromArgb(255, 38, 38, 43)
            : Color.FromArgb(255, 235, 235, 240);
        bar.ButtonPressedBackgroundColor = dark
            ? Color.FromArgb(255, 52, 52, 58)
            : Color.FromArgb(255, 224, 224, 230);
        bar.ButtonHoverForegroundColor = foreground;
        bar.ButtonPressedForegroundColor = foreground;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);
}
