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
/// custom Mica title bar. In full-screen mode, the tab strip remains permanently visible
/// along the top of the screen for rapid switching via Ctrl+Tab or pointer clicks.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly AppOptions _startupOptions;
    private bool _isClosed;
    private bool _allowImmediateClose;
    private bool _isClosingPromptActive;

    public MainWindow()
    {
        _startupOptions = AppOptions.Parse(Environment.GetCommandLineArgs().Skip(1).ToArray());
        CurrentThemePreference = ParseTheme(_startupOptions.Theme);

        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SetTitleBar(CustomDragRegion);

        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(iconPath))
                AppWindow.SetIcon(iconPath);

            string pngIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png");
            if (File.Exists(pngIconPath))
                TitleBarBrandIcon.Source = new BitmapImage(new Uri(pngIconPath));
        }
        catch
        {
            // Icon loading must never block window startup.
        }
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

        ApplyWindowTheme();
        SetInitialWindowSize();

        CreateTab(_startupOptions, filePath: null, select: true);
    }

    public ReaderThemePreference CurrentThemePreference { get; private set; }
    public bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
    public bool IsEffectiveDarkTheme => CurrentThemePreference switch
    {
        ReaderThemePreference.Dark => true,
        ReaderThemePreference.Light => false,
        _ => WindowRoot.IsLoaded
            ? WindowRoot.ActualTheme == ElementTheme.Dark
            : IsSystemThemeDark()
    };

    public void ToggleFullScreen() => SetFullScreen(!IsFullScreen);

    public void SetFullScreen(bool fullScreen)
    {
        if (fullScreen == IsFullScreen)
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
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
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
        if (CurrentThemePreference == preference)
            return;
        CurrentThemePreference = preference;
        ApplyWindowTheme();
    }

    public void CycleThemePreference()
    {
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
    }

    private void WindowRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTitleBarDragRegion();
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
        CustomDragRegion.MinWidth = Math.Max(164, rightInset + 32);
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

    private void ExitFullScreenTabButton_Click(object sender, RoutedEventArgs e)
        => SetFullScreen(false);

    // ---------------------------------------------------------------------
    // Tab management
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

    public IReadOnlyList<(int Index, string Title, bool IsSelected)> GetOpenTabSummaries(MainPage current)
    {
        var list = new List<(int, string, bool)>(DocumentTabs.TabItems.Count);
        for (int i = 0; i < DocumentTabs.TabItems.Count; i++)
        {
            if (DocumentTabs.TabItems[i] is TabViewItem { Content: MainPage page })
                list.Add((i, page.TabTitle, ReferenceEquals(page, current)));
        }
        return list;
    }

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

    private TabViewItem CreateTab(AppOptions? startupOptions, string? filePath, bool select)
    {
        var page = new MainPage(startupOptions, filePath);
        page.TabMetadataChanged += OnPageTabMetadataChanged;
        page.OpenFilesRequested += OnPageOpenFilesRequestedAsync;
        page.CloseTabRequested += OnPageCloseTabRequested;
        page.SyncThemeChrome(CurrentThemePreference, IsEffectiveDarkTheme);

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
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        newTabItem.Click += (_, _) => CreateTab(null, filePath: null, select: true);

        var revealItem = new MenuFlyoutItem
        {
            Text = "在资源管理器中显示",
            Icon = new FontIcon { Glyph = "\uEC50" }
        };
        revealItem.Click += (_, _) =>
        {
            if (tab.Content is MainPage page)
                page.RevealCurrentDocumentInExplorer();
        };

        var closeItem = new MenuFlyoutItem
        {
            Text = "关闭标签页",
            Icon = new FontIcon { Glyph = "\uE711" }
        };
        closeItem.Click += (_, _) => _ = CloseTabAsync(tab);

        var closeOthersItem = new MenuFlyoutItem { Text = "关闭其他标签页" };
        closeOthersItem.Click += (_, _) => _ = CloseOtherTabsAsync(tab);

        var closeRightItem = new MenuFlyoutItem { Text = "关闭右侧标签页" };
        closeRightItem.Click += (_, _) => _ = CloseTabsToRightAsync(tab);

        var flyout = new MenuFlyout();
        flyout.Items.Add(newTabItem);
        flyout.Items.Add(revealItem);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(closeItem);
        flyout.Items.Add(closeOthersItem);
        flyout.Items.Add(closeRightItem);

        flyout.Opening += (_, _) =>
        {
            int idx = DocumentTabs.TabItems.IndexOf(tab);
            int total = DocumentTabs.TabItems.Count;
            revealItem.IsEnabled = tab.Content is MainPage { HasDocument: true };
            closeOthersItem.IsEnabled = total > 1;
            closeRightItem.IsEnabled = idx >= 0 && idx < total - 1;
        };
        return flyout;
    }

    private void OnPageTabMetadataChanged(MainPage page)
    {
        foreach (object item in DocumentTabs.TabItems)
        {
            if (item is TabViewItem tab && ReferenceEquals(tab.Content, page))
            {
                tab.Header = page.TabTitle;
                tab.IconSource = CreateTabIcon(page.HasDocument);
                ToolTipService.SetToolTip(tab, page.TabToolTip);
                break;
            }
        }
        UpdateWindowTitleFromSelectedTab();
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

        foreach (string rawPath in filePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string fullPath;
            try { fullPath = Path.GetFullPath(rawPath); }
            catch { continue; }
            if (!File.Exists(fullPath)) continue;

            TabViewItem? existing = FindTabByFilePath(fullPath);
            if (existing is not null)
            {
                lastTargetTab = existing;
                continue;
            }

            if (reusableEmptyPage is not null)
            {
                MainPage emptyPage = reusableEmptyPage;
                reusableEmptyPage = null;
                TabViewItem? ownerTab = FindTabForPage(emptyPage);
                if (ownerTab is not null)
                    DocumentTabs.SelectedItem = ownerTab;
                await emptyPage.OpenFileFromShellAsync(fullPath);
                lastTargetTab = ownerTab ?? lastTargetTab;
            }
            else
            {
                TabViewItem created = CreateTab(null, fullPath, select: true);
                lastTargetTab = created;
            }
        }

        if (lastTargetTab is not null)
            DocumentTabs.SelectedItem = lastTargetTab;
    }

    private TabViewItem? FindTabByFilePath(string fullPath)
    {
        foreach (object item in DocumentTabs.TabItems)
        {
            if (item is TabViewItem { Content: MainPage page } tab &&
                !string.IsNullOrEmpty(page.CurrentFilePath) &&
                string.Equals(Path.GetFullPath(page.CurrentFilePath), fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return tab;
            }
        }
        return null;
    }

    private TabViewItem? FindTabForPage(MainPage page)
    {
        foreach (object item in DocumentTabs.TabItems)
        {
            if (item is TabViewItem tab && ReferenceEquals(tab.Content, page))
                return tab;
        }
        return null;
    }

    private async Task<bool> CloseTabAsync(TabViewItem tab)
    {
        if (tab.Content is not MainPage page)
        {
            DocumentTabs.TabItems.Remove(tab);
            return true;
        }

        if (DocumentTabs.TabItems.Count <= 1)
        {
            if (page.HasDocument)
                return await page.CloseDocumentToEmptyStateAsync();
            Close();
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
    }

    // ---------------------------------------------------------------------
    // Global tab & fullscreen keyboard shortcuts + drag-and-drop
    // ---------------------------------------------------------------------

    private void MainWindow_Activated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        if (_isClosed || args.WindowActivationState == Microsoft.UI.Xaml.WindowActivationState.Deactivated)
            return;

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

        // New empty tab: Ctrl+T
        if (ctrl && !alt && !shift && key == VirtualKey.T)
        {
            e.Handled = true;
            CreateTab(null, filePath: null, select: true);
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

    private void SetInitialWindowSize()
    {
        nint hwnd = WindowNative.GetWindowHandle(this);
        double scale = GetDpiForWindow(hwnd) / 96.0;
        DisplayArea display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        RectInt32 work = display.WorkArea;
        int width = Math.Min((int)(1280 * scale), work.Width - 24);
        int height = Math.Min((int)(840 * scale), work.Height - 24);
        int x = work.X + (work.Width - width) / 2;
        int y = work.Y + (work.Height - height) / 2;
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

    private void ApplyTitleBarTheme()
    {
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

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);
}
