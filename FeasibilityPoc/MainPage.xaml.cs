using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using FeasibilityPoc.Controls;
using FeasibilityPoc.Core;
using FeasibilityPoc.Models;
using FeasibilityPoc.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using WinRT.Interop;
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace FeasibilityPoc;

public sealed partial class MainPage : Page, IPdfPageSurfaceHost
{
    private const double ContinuousTopMargin = 28;
    private const double ContinuousPageSpacing = 16;
    private const int MaxReadyPages = 14;
    private const int MaxReadyThumbnails = 64;
    private const int MaxCachedInteractivePages = 40;
    private const int MaxHistoryEntries = 64;
    private const int MaxSearchMatches = 2000;
    private const int MaxAnnotationHistoryEntries = 100;
    private const long MaxReadyPixelBytes = 160L * 1024 * 1024;
    private const double MaxContinuousPageHeightDip = 8192;
    private const double PdfPointToDip = 96.0 / 72.0;
    private const double MinZoomFactor = 0.25;
    private const double MaxZoomFactor = 4.0;
    private const double ZoomStepRatio = 1.25;
    private const VirtualKey VirtualKeyOemPlus = (VirtualKey)187;
    private const VirtualKey VirtualKeyOemMinus = (VirtualKey)189;
    private const VirtualKey VirtualKeyOpenBracket = (VirtualKey)219;
    private const VirtualKey VirtualKeyCloseBracket = (VirtualKey)221;

    private enum ViewMode { Continuous, DoubleContinuous, Single, Double }
    private enum SidebarTab { Outline, Thumbnails, Annotations, Search }
    private enum PageZoomMode { Fit, FitPage, FitWidth, ActualSize, Custom }
    private enum AnnotationToolMode { None, AutoHighlight, AutoUnderline, AutoStrikeOut, PlaceSingleSticky, PlaceContinuousSticky }
    private enum AnnotationColorPreset { Yellow, Green, Blue, Pink, Purple }
    private enum AnnotationHistoryOpKind { Add, Edit, Delete }

    private sealed class AnnotationSnapshot
    {
        public required int PageIndex { get; init; }
        public required string UniqueName { get; init; }
        public int FallbackAnnotIndex { get; init; } = -1;
        public required int Subtype { get; init; }
        public IReadOnlyList<PdfNormalizedRect> HitRects { get; init; } = Array.Empty<PdfNormalizedRect>();
        public PdfNormalizedRect Bounds { get; init; }
        public byte ColorR { get; init; }
        public byte ColorG { get; init; }
        public byte ColorB { get; init; }
        public string Contents { get; init; } = string.Empty;
        public string Author { get; init; } = string.Empty;
    }

    private sealed class AnnotationHistoryAction
    {
        public required AnnotationHistoryOpKind Kind { get; init; }
        public required string Label { get; init; }
        public required int BeforeStateToken { get; init; }
        public required int AfterStateToken { get; init; }
        public required IReadOnlyList<AnnotationSnapshot> Items { get; init; }
        public string OldContents { get; init; } = string.Empty;
        public (byte R, byte G, byte B) OldColor { get; init; }
        public string NewContents { get; init; } = string.Empty;
        public (byte R, byte G, byte B) NewColor { get; init; }
    }

    private readonly record struct RenderResult(PooledPageBitmap? Bitmap, double Milliseconds);
    private readonly record struct NavHistoryEntry(int PageIndex, double Ratio);
    private readonly record struct ContinuousCenterAnchor(int PageIndex, double VerticalRatio, double GapOffsetDip, double RowHorizRatio);
    private readonly record struct PagedCenterAnchor(double HorizRatio, double VertRatio);
    private readonly record struct VisualCenterAnchor(
        bool HasSurface,
        int PageIndex,
        double NormX,
        double ExtraGapX,
        double NormY,
        double ExtraGapY,
        ContinuousCenterAnchor ContinuousFallback,
        PagedCenterAnchor PagedFallback);

    private static int _nextRadioScopeId;
    private readonly string _radioScope = $"page{Interlocked.Increment(ref _nextRadioScopeId)}";
    private readonly MainWindow? _ownerWindow;
    private readonly AppOptions _options;
    private MenuBarStandard _menuBarStandard = MenuBarStandard.Microsoft;
    private string? _initialFilePath;
    private int? _initialRestorePage;
    private double _initialRestoreRatio;
    private Action? _workspaceChangedHandler;
    private readonly List<PdfPageVm> _pages = new();
    private readonly List<PdfSpreadRowVm> _spreadRows = new();
    private readonly List<PdfThumbnailVm> _thumbnails = new();
    private readonly List<double> _pageTops = new();
    private readonly List<double> _pageBottoms = new();
    private readonly List<double> _thumbTops = new();
    private readonly List<double> _thumbBottoms = new();
    private readonly List<int> _renderQueue = new();
    private readonly List<int> _thumbQueue = new();
    private readonly HashSet<int> _inflight = new();
    private readonly HashSet<int> _thumbInflight = new();
    private readonly HashSet<int> _failedPages = new();
    private readonly HashSet<int> _readyThumbIndices = new();
    private readonly Dictionary<int, long> _readyPageBytes = new();
    private readonly HashSet<PdfPageSurface> _activeSurfaces = new();
    private readonly Queue<int> _interactiveCacheOrder = new();
    private readonly HashSet<int> _interactiveLoading = new();
    private readonly List<(int PageIndex, int StartChar, int EndChar)> _selectedRanges = new();
    private readonly List<NavHistoryEntry> _backStack = new();
    private readonly List<NavHistoryEntry> _forwardStack = new();
    private readonly List<PdfSearchMatch> _searchMatches = new();
    private readonly Dictionary<int, List<PdfNormalizedRect>> _searchRectsByPage = new();
    private readonly List<PdfPageAnnotation> _allAnnotations = new();
    private readonly List<AnnotationHistoryAction> _annotUndoStack = new();
    private readonly List<AnnotationHistoryAction> _annotRedoStack = new();
    private readonly List<double> _renderTimes = new();
    private readonly List<double> _frameIntervals = new();

    private PdfiumDocument? _document;
    private DispatcherQueueTimer? _resizeTimer;
    private DispatcherQueueTimer? _zoomDebounceTimer;
    private DispatcherQueueTimer? _pinchCommitTimer;
    private DispatcherQueueTimer? _detailTileTimer;
    private DispatcherQueueTimer? _searchDebounceTimer;
    private PointerEventHandler? _stageWheelHandler;
    private PointerEventHandler? _stagePressedHandler;
    private PointerEventHandler? _menuBarPressedHandler;
    private ContentDialog? _activeDialog;
    private Flyout? _activeAnnotationFlyout;
    private KeyRoutedEventArgs? _lastRoutedKeyArgs;
    private ViewMode _viewMode = ViewMode.Continuous;
    private ViewMode _layoutViewMode = ViewMode.Continuous;
    private SidebarTab _sidebarTab = SidebarTab.Outline;
    private AnnotationToolMode _annotToolMode = AnnotationToolMode.None;
    private AnnotationColorPreset _annotColorPreset = AnnotationColorPreset.Yellow;
    private string _searchQueryText = string.Empty;
    private string _lastExecutedSearchQuery = string.Empty;
    private bool _searchMatchCase;
    private bool _searchWholeWord;
    private bool _isSearching;
    private bool _hasCompletedSearchForCurrentQuery;
    private bool _suppressSearchUiSync;
    private bool? _cachedDocHasExtractableText;
    private bool _showAnnotationsOnPage = true;
    private bool _hasUnsavedAnnotations;
    private int _annotStateToken;
    private int _savedAnnotStateToken;
    private int _nextAnnotStateToken;
    private ReaderThemePreference _themePreference = ReaderThemePreference.System;
    private PageZoomMode _zoomMode = PageZoomMode.Fit;
    private PageZoomMode _layoutZoomMode = PageZoomMode.Fit;
    private PdfOutlineSource _outlineSource = PdfOutlineSource.None;
    private bool _showSidebar = true;
    private bool _userChoseSidebarTab;
    private bool _suppressSidebarSelectorSync;
    private bool _isPointerOverSidebar;
    private bool _showInspector;
    private bool _preferInspectorInCompactWidth;
    private const double DefaultInspectorWidth = 300.0;
    private const double MinInspectorWidth = 272.0;
    private const double DualPaneInlineMinWidth = 820.0;
    private const double MinStageInlineWidth = 240.0;
    private const double DefaultSidebarWidth = 296.0;
    private const double MinSidebarWidth = 268.0;
    private const double MaxSidebarWidth = 460.0;
    private const double SnapCollapseSidebarThreshold = 148.0;
    private const double SnapReopenSidebarThreshold = 180.0;
    private int _inspectorTabIndex;
    private int _copyPathFeedbackSeq;
    private int _lastInspectorPage = -1;
    private int _lastInspectorPageCount = -1;
    private string _lastInspectorZoomLabel = string.Empty;
    private int _lastInspectorOutlineCount = -1;
    private int _lastInspectorAnnotCount = -1;
    private bool _lastInspectorUnsaved;

    private bool _suppressOutlineSelectionNav;
    private bool _suppressSearchListNav;
    private bool _suppressPagerSelectionChanged;
    private bool _suppressSplitViewPaneClosed;
    private double _preferredSidebarWidth = DefaultSidebarWidth;
    private bool _isDraggingSidebarResizer;
    private bool _sidebarSnapCollapsedDuringDrag;
    private uint _sidebarResizerPointerId;
    private readonly UISettings _uiSettings = new();
    private readonly Dictionary<UIElement, int> _motionTokens = new();
    private readonly HashSet<UIElement> _hoveredFloatingPagers = new();
    private long _lastSidebarOpenAnimTick;
    private bool _isInitialized;
    private bool _isDisposed;
    private bool _invertPageColors;
    private bool _invertFollowsAppTheme = true;
    private bool _effectiveAppDark;
    private bool _pendingThemeRenderRefresh;
    private bool _coverPageAlone = true;
    private bool _layoutCoverPageAlone = true;
    private bool _pumpRunning;
    private bool _thumbPumpRunning;
    private bool _continuousLayoutValid;
    private bool _errorShownForEpoch;
    private bool _isOpticalPinchActive;
    private bool _isCommittingOpticalZoom;
    private double _rasterScale = 1;
    private double _layoutRasterScale = -1;
    private double _layoutStageWidth;
    private double _layoutStageHeight;
    private double _zoomFactor = 1.0;
    private double _layoutZoomFactor = -1;
    private double _pinchBaseZoomScale = 1.0;
    private double _pagedLayoutLeftWidth;
    private double _pagedLayoutLeftHeight;
    private double _pagedLayoutRightWidth;
    private double _pagedLayoutRightHeight;
    private int _layoutEpoch;
    private int _pagedEpoch;
    private int _thumbEpoch;
    private int _tileEpoch;
    private int _interactiveEpoch;
    private int _searchEpoch;
    private int _annotListEpoch;
    private int _openRequestId;
    private int _outlineNodeCount;
    private int _currentPage;
    private int _selectedThumbPage = -1;
    private int _activeSearchMatchIndex = -1;
    private int _visibleFirst;
    private int _visibleLast;
    private int _visibleStart;
    private int _visibleEnd;
    private int _thumbVisibleStart;
    private int _thumbVisibleEnd;
    private int _wheelRemainder;
    private int _zoomAnchorSeq;
    private PointerRoutedEventArgs? _lastZoomWheelArgs;
    private long _totalReadyBytes;

    // Text selection & pointer click state
    private PdfPageSurface? _capturedSurface;
    private Point _pointerDownRootPoint;
    private bool _isPointerPressedOnPage;
    private bool _isDraggingSelection;
    private (int PageIndex, int CharIndex) _selectionAnchor = (-1, -1);
    private (int PageIndex, int CharIndex) _selectionFocus = (-1, -1);
    private PdfPageLink? _pendingClickLink;
    private PdfPageAnnotation? _pendingClickAnnotation;

    private bool IsContinuousActive => IsContinuousMode(_viewMode);
    private static bool IsContinuousMode(ViewMode mode) => mode is ViewMode.Continuous or ViewMode.DoubleContinuous;

    public bool HasDocument => _document is not null;
    public bool HasUnsavedChanges => _document is not null && _hasUnsavedAnnotations;
    public string? CurrentFilePath => _document?.FilePath;
    public string TabTitle => _document is not null
        ? (_hasUnsavedAnnotations ? $"● {Path.GetFileName(_document.FilePath)}" : Path.GetFileName(_document.FilePath))
        : "新标签页";
    public string? TabToolTip => _document?.FilePath;

    public event Action<MainPage>? TabMetadataChanged;
    public event Func<MainPage, IReadOnlyList<string>, Task>? OpenFilesRequested;
    public event Action<MainPage>? CloseTabRequested;

    private MainWindow? OwnerWindow => _ownerWindow ?? App.ActiveWindow;

    public MainPage() : this(null, null, null, null, 0.0)
    {
    }

    public MainPage(AppOptions? startupOptions, string? initialFilePath)
        : this(null, startupOptions, initialFilePath, null, 0.0)
    {
    }

    public MainPage(
        MainWindow? ownerWindow,
        AppOptions? startupOptions,
        string? initialFilePath,
        int? initialRestorePage = null,
        double initialRestoreRatio = 0.0)
    {
        _ownerWindow = ownerWindow;
        _options = startupOptions ?? AppOptions.Empty;
        _invertFollowsAppTheme = !_options.InvertColors;
        _invertPageColors = _options.InvertColors;
        _initialFilePath = string.IsNullOrWhiteSpace(initialFilePath) ? _options.FilePath : initialFilePath;
        _initialRestorePage = initialRestorePage;
        _initialRestoreRatio = initialRestoreRatio;
        InitializeComponent();
        AssignScopedRadioGroupNames();
        WireInteractiveMotionHandlers();
    }

    private void AssignScopedRadioGroupNames()
    {
        string sidebarGroup = $"{_radioScope}.Sidebar";
        MsMenuViewThumbnails.GroupName = sidebarGroup;
        MsMenuViewOutline.GroupName = sidebarGroup;
        MsMenuViewAnnotationsSidebar.GroupName = sidebarGroup;
        MsMenuViewSearchSidebar.GroupName = sidebarGroup;

        string viewModeGroup = $"{_radioScope}.ViewMode";
        MsMenuViewContinuous.GroupName = viewModeGroup;
        MsMenuViewSingle.GroupName = viewModeGroup;
        MsMenuViewDouble.GroupName = viewModeGroup;
        MsMenuViewDoubleContinuous.GroupName = viewModeGroup;

        string zoomGroup = $"{_radioScope}.ZoomPreset";
        MsMenuViewActualSize.GroupName = zoomGroup;
        MsMenuViewFit.GroupName = zoomGroup;
        MsMenuViewFitPage.GroupName = zoomGroup;
        MsMenuViewFitWidth.GroupName = zoomGroup;

        string themeGroup = $"{_radioScope}.Theme";
        MsMenuThemeSystem.GroupName = themeGroup;
        MsMenuThemeLight.GroupName = themeGroup;
        MsMenuThemeDark.GroupName = themeGroup;

        string invertGroup = $"{_radioScope}.Invert";
        MsMenuInvertFollowApp.GroupName = invertGroup;
        MsMenuInvertOn.GroupName = invertGroup;
        MsMenuInvertOff.GroupName = invertGroup;

        string annotToolGroup = $"{_radioScope}.AnnotTool";
        MsMenuAnnotToolNone.GroupName = annotToolGroup;
        MsMenuAnnotToolHighlight.GroupName = annotToolGroup;
        MsMenuAnnotToolUnderline.GroupName = annotToolGroup;
        MsMenuAnnotToolStrikeOut.GroupName = annotToolGroup;
        MsMenuAnnotToolSingleSticky.GroupName = annotToolGroup;
        MsMenuAnnotToolSticky.GroupName = annotToolGroup;

        string annotColorGroup = $"{_radioScope}.AnnotColor";
        MsMenuAnnotColorYellow.GroupName = annotColorGroup;
        MsMenuAnnotColorGreen.GroupName = annotColorGroup;
        MsMenuAnnotColorBlue.GroupName = annotColorGroup;
        MsMenuAnnotColorPink.GroupName = annotColorGroup;
        MsMenuAnnotColorPurple.GroupName = annotColorGroup;

        string msStandardGroup = $"{_radioScope}.MsHelpStandard";
        MsMenuHelpStandardMicrosoft.GroupName = msStandardGroup;
        MsMenuHelpStandardApple.GroupName = msStandardGroup;

        string appleStandardGroup = $"{_radioScope}.AppleHelpStandard";
        AppleMenuHelpStandardMicrosoft.GroupName = appleStandardGroup;
        AppleMenuHelpStandardApple.GroupName = appleStandardGroup;
    }

    public (int PageIndex, double Ratio) CaptureNavigationSnapshot()
    {
        if (_document is null) return (0, 0.0);
        NavHistoryEntry entry = CaptureCurrentNavEntry();
        return (entry.PageIndex, entry.Ratio);
    }

    public async Task<bool> OpenFileFromShellAsync(string path)
    {
        if (_isDisposed) return false;
        if (!_isInitialized)
        {
            _initialFilePath = path;
            return true;
        }
        return await OpenDocumentAsync(path);
    }

    public async Task<bool> CloseDocumentToEmptyStateAsync()
    {
        if (_isDisposed) return true;
        if (!await ConfirmCanCloseAsync())
            return false;
        CloseCurrentDocument();
        return true;
    }

    public void CloseDocumentToEmptyState()
    {
        if (!_isDisposed)
            CloseCurrentDocument();
    }

    public async Task<bool> ConfirmCanCloseAsync()
    {
        if (_isDisposed || _document is null || !_hasUnsavedAnnotations || XamlRoot is null)
            return true;

        var dialog = new ContentDialog
        {
            Title = "保存批注更改？",
            Content = $"“{Path.GetFileName(_document.FilePath)}”包含未保存的批注修改。是否在关闭前保存？",
            PrimaryButtonText = "保存",
            SecondaryButtonText = "不保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        ContentDialogResult result = await ShowExclusiveDialogResultAsync(dialog);
        if (result == ContentDialogResult.Primary)
            return await SaveDocumentAsync(saveAs: false);
        return result == ContentDialogResult.Secondary;
    }

    public void SyncThemeChrome(ReaderThemePreference preference, bool isEffectiveDark)
    {
        _themePreference = preference;
        _effectiveAppDark = isEffectiveDark;

        bool isSystem = _themePreference == ReaderThemePreference.System;
        bool isLight = _themePreference == ReaderThemePreference.Light;
        bool isDark = _themePreference == ReaderThemePreference.Dark;

        MsMenuThemeSystem.IsChecked = isSystem;
        MsMenuThemeLight.IsChecked = isLight;
        MsMenuThemeDark.IsChecked = isDark;

        AppleMenuThemeSystem.IsChecked = isSystem;
        AppleMenuThemeLight.IsChecked = isLight;
        AppleMenuThemeDark.IsChecked = isDark;

        if (_invertFollowsAppTheme)
        {
            if (!_isInitialized)
            {
                _invertPageColors = isEffectiveDark;
                UpdateInvertColorsChrome();
            }
            else if (!_isDisposed)
            {
                _ = SetInvertPageColorsAsync(isEffectiveDark, fromManualUserAction: false);
            }
        }
        else if (_isInitialized && !_isDisposed)
        {
            UpdateInvertColorsChrome();
        }
    }

    public void OnTabActivated()
    {
        if (_isDisposed || !_isInitialized) return;
        _rasterScale = XamlRoot?.RasterizationScale ?? _rasterScale;
        PlayEntranceMicroAnimation(Stage, 0f, 4f, startOpacity: 0.72, durationMs: 135);

        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_isDisposed) return;
            try
            {
                RefreshAllMenuStates();
                if (_document is not null)
                {
                    if (_pendingThemeRenderRefresh)
                    {
                        _pendingThemeRenderRefresh = false;
                        RefreshThumbnailWindow();
                        await RefreshThemeRenderingAsync();
                    }
                    await HandleResizeAsync();
                }
            }
            catch
            {
                // Preserve current view if deferred resize check fails during tab transition.
            }

            if (!_isDisposed && !IsTextInputFocused())
                FocusReaderStage();
        });
    }

    public void OnTabDeactivated()
    {
        if (_isDisposed) return;
        _resizeTimer?.Stop();
        _zoomDebounceTimer?.Stop();
        _pinchCommitTimer?.Stop();
        _detailTileTimer?.Stop();
        _searchDebounceTimer?.Stop();
        ReleaseSurfacePointerCapture(null);
        ResetOpticalZoomIfNeeded();

        if (_document is null) return;

        foreach (PdfPageVm vm in _pages)
            vm.ClearTile();
        if (IsContinuousActive)
            TrimReadyPages(maxPages: 2, maxBytes: 28L * 1024 * 1024);
    }

    public void DisposeTab()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _openRequestId++;
        _layoutEpoch++;
        _pagedEpoch++;
        _thumbEpoch++;
        _tileEpoch++;
        _interactiveEpoch++;
        _searchEpoch++;
        _annotListEpoch++;
        _renderQueue.Clear();
        _thumbQueue.Clear();
        _inflight.Clear();
        _thumbInflight.Clear();
        _interactiveLoading.Clear();
        _interactiveCacheOrder.Clear();
        ClearAllContinuousPageSources();
        ClearAllThumbnailSources();
        Repeater.ItemsSource = null;
        SpreadRepeater.ItemsSource = null;
        ThumbnailRepeater.ItemsSource = null;
        AnnotationsList.ItemsSource = null;
        SearchResultsList.ItemsSource = null;
        if (_workspaceChangedHandler is not null)
        {
            App.WorkspaceChanged -= _workspaceChangedHandler;
            _workspaceChangedHandler = null;
        }
        _motionTokens.Clear();
        _hoveredFloatingPagers.Clear();
        LeftPageSurface.DataContext = null;
        RightPageSurface.DataContext = null;
        PreviewKeyDown -= MainPage_PreviewKeyDown;
        if (_stageWheelHandler is not null)
            Stage.RemoveHandler(UIElement.PointerWheelChangedEvent, _stageWheelHandler);
        if (_stagePressedHandler is not null)
            Stage.RemoveHandler(UIElement.PointerPressedEvent, _stagePressedHandler);
        if (_menuBarPressedHandler is not null)
        {
            MicrosoftMenuBar.RemoveHandler(UIElement.PointerPressedEvent, _menuBarPressedHandler);
            AppleMenuBar.RemoveHandler(UIElement.PointerPressedEvent, _menuBarPressedHandler);
        }
        MicrosoftMenuBar.GettingFocus -= AppMenuBar_GettingFocus;
        AppleMenuBar.GettingFocus -= AppMenuBar_GettingFocus;
        Sidebar.PointerEntered -= Sidebar_PointerEntered;
        Sidebar.PointerExited -= Sidebar_PointerExited;
        OutlineTree.ItemInvoked -= OutlineTree_ItemInvoked;
        OutlineTree.Expanding -= OutlineTree_Expanding;
        Loaded -= PageRoot_Loaded;
        Unloaded -= PageRoot_Unloaded;
        _activeAnnotationFlyout?.Hide();
        _activeAnnotationFlyout = null;
        _activeDialog?.Hide();
        _activeDialog = null;
        _resizeTimer?.Stop();
        _zoomDebounceTimer?.Stop();
        _pinchCommitTimer?.Stop();
        _detailTileTimer?.Stop();
        _searchDebounceTimer?.Stop();
        _document?.Dispose();
        _document = null;
    }

    private async void PageRoot_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isDisposed) return;
        if (_isInitialized)
        {
            OnTabActivated();
            return;
        }
        _isInitialized = true;
        TraceLog.Write("PageRoot_Loaded");

        _rasterScale = XamlRoot?.RasterizationScale ?? 1.0;
        _themePreference = OwnerWindow?.CurrentThemePreference ?? ParseTheme(_options.Theme);
        _menuBarStandard = OwnerWindow?.CurrentMenuBarStandard
            ?? (Application.Current is App appForMenu
                ? appForMenu.GlobalMenuBarStandard
                : (_options.MenuBar?.ToLowerInvariant() is "apple" or "macos"
                    ? MenuBarStandard.Apple
                    : MenuBarStandard.Microsoft));
        bool effectiveDark = OwnerWindow?.IsEffectiveDarkTheme ?? (ActualTheme == ElementTheme.Dark);
        _viewMode = ParseMode(_options.Mode) ?? ViewMode.Continuous;

        if (_options.ShowSidebar is bool showSidebar)
        {
            _showSidebar = showSidebar;
        }
        UpdateSplitViewAndStageChrome();

        if (LeftPageShadow.Receivers.Count == 0)
            LeftPageShadow.Receivers.Add(PagedShadowReceiver);
        if (RightPageShadow.Receivers.Count == 0)
            RightPageShadow.Receivers.Add(PagedShadowReceiver);
        if (BannerShadow.Receivers.Count == 0)
            BannerShadow.Receivers.Add(StageShadowReceiver);

        _invertFollowsAppTheme = !_options.InvertColors;
        _invertPageColors = _options.InvertColors || (_invertFollowsAppTheme && effectiveDark);
        EnsureMenuAcceleratorHintsVisible(MicrosoftMenuBar);
        EnsureMenuAcceleratorHintsVisible(AppleMenuBar);
        SyncMenuBarStandard(_menuBarStandard);
        SyncThemeChrome(_themePreference, effectiveDark);
        UpdateInvertColorsChrome();
        UpdateModeButtons();
        UpdatePageChrome();
        ShowNoDocumentState();

        DispatcherQueue queue = DispatcherQueue.GetForCurrentThread();
        _resizeTimer = queue.CreateTimer();
        _resizeTimer.Interval = TimeSpan.FromMilliseconds(180);
        _resizeTimer.IsRepeating = false;
        _resizeTimer.Tick += ResizeTimer_Tick;

        _zoomDebounceTimer = queue.CreateTimer();
        _zoomDebounceTimer.Interval = TimeSpan.FromMilliseconds(110);
        _zoomDebounceTimer.IsRepeating = false;
        _zoomDebounceTimer.Tick += ZoomDebounceTimer_Tick;

        _pinchCommitTimer = queue.CreateTimer();
        _pinchCommitTimer.Interval = TimeSpan.FromMilliseconds(140);
        _pinchCommitTimer.IsRepeating = false;
        _pinchCommitTimer.Tick += PinchCommitTimer_Tick;

        _detailTileTimer = queue.CreateTimer();
        _detailTileTimer.Interval = TimeSpan.FromMilliseconds(120);
        _detailTileTimer.IsRepeating = false;
        _detailTileTimer.Tick += DetailTileTimer_Tick;

        _searchDebounceTimer = queue.CreateTimer();
        _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(180);
        _searchDebounceTimer.IsRepeating = false;
        _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;

        PreviewKeyDown += MainPage_PreviewKeyDown;
        _stageWheelHandler = new PointerEventHandler(Stage_PointerWheelChanged);
        _stagePressedHandler = new PointerEventHandler(Stage_PointerPressed);
        _menuBarPressedHandler = new PointerEventHandler((_, _) => RefreshAllMenuStates());
        Stage.AddHandler(UIElement.PointerWheelChangedEvent, _stageWheelHandler, handledEventsToo: true);
        Stage.AddHandler(UIElement.PointerPressedEvent, _stagePressedHandler, handledEventsToo: true);
        MicrosoftMenuBar.AddHandler(UIElement.PointerPressedEvent, _menuBarPressedHandler, handledEventsToo: true);
        AppleMenuBar.AddHandler(UIElement.PointerPressedEvent, _menuBarPressedHandler, handledEventsToo: true);
        MicrosoftMenuBar.GettingFocus += AppMenuBar_GettingFocus;
        AppleMenuBar.GettingFocus += AppMenuBar_GettingFocus;
        _workspaceChangedHandler = () =>
        {
            if (_isDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isDisposed && _isInitialized)
                    RefreshWindowMenuItems();
            });
        };
        App.WorkspaceChanged += _workspaceChangedHandler;
        Sidebar.PointerEntered += Sidebar_PointerEntered;
        Sidebar.PointerExited += Sidebar_PointerExited;
        OutlineTree.ItemInvoked += OutlineTree_ItemInvoked;
        OutlineTree.Expanding += OutlineTree_Expanding;
        Unloaded += PageRoot_Unloaded;
        UpdateZoomChrome();
        RefreshAllMenuStates();

        string? fileToOpen = _initialFilePath;
        _initialFilePath = null;
        if (string.IsNullOrWhiteSpace(fileToOpen))
            return;

        bool opened = await OpenDocumentAsync(fileToOpen);
        TraceLog.Write($"OpenDocumentAsync returned {opened}");
        if (!opened)
        {
            if (_options.Benchmark)
                await WriteBenchmarkFailureAsync("无法打开指定的 PDF。");
            return;
        }

        if (_initialRestorePage is int restorePage && restorePage >= 0)
        {
            double restoreRatio = _initialRestoreRatio;
            _initialRestorePage = null;
            _initialRestoreRatio = 0.0;
            await NavigateToLocationAsync(restorePage, restoreRatio, animate: false);
        }
        else if (_options.Page is int page && page > 0)
        {
            await NavigateToPageAsync(page - 1, animate: false);
        }

        if (_options.Benchmark)
        {
            TraceLog.Write("Starting benchmark");
            await RunBenchmarkAsync();
            TraceLog.Write("Benchmark method returned");
        }
    }

    private void PageRoot_Unloaded(object sender, RoutedEventArgs e)
    {
        // TabView unloads inactive tab content when switching tabs; trim prefetch without closing PDFium.
        OnTabDeactivated();
    }

    // ---------------------------------------------------------------------
    // Theme & optional page color inversion
    // ---------------------------------------------------------------------

    private void Sidebar_PointerEntered(object sender, PointerRoutedEventArgs e) => _isPointerOverSidebar = true;
    private void Sidebar_PointerExited(object sender, PointerRoutedEventArgs e) => _isPointerOverSidebar = false;

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            app.CycleGlobalThemePreference();
            return;
        }
        if (OwnerWindow is not null)
        {
            OwnerWindow.CycleThemePreference();
            return;
        }

        ReaderThemePreference next = _themePreference switch
        {
            ReaderThemePreference.System => ReaderThemePreference.Light,
            ReaderThemePreference.Light => ReaderThemePreference.Dark,
            _ => ReaderThemePreference.System
        };
        bool effectiveDark = next == ReaderThemePreference.Dark ||
                             (next == ReaderThemePreference.System && ActualTheme == ElementTheme.Dark);
        SyncThemeChrome(next, effectiveDark);
    }

    private void UpdateInvertColorsChrome()
    {
        bool followApp = _invertFollowsAppTheme;
        bool invertOn = !_invertFollowsAppTheme && _invertPageColors;
        bool invertOff = !_invertFollowsAppTheme && !_invertPageColors;

        MsMenuInvertFollowApp.IsChecked = followApp;
        MsMenuInvertOn.IsChecked = invertOn;
        MsMenuInvertOff.IsChecked = invertOff;

        AppleMenuInvertFollowApp.IsChecked = followApp;
        AppleMenuInvertOn.IsChecked = invertOn;
        AppleMenuInvertOff.IsChecked = invertOff;
    }

    public void SyncMenuBarStandard(MenuBarStandard standard)
    {
        _menuBarStandard = standard;
        MicrosoftMenuBar.Visibility = standard == MenuBarStandard.Microsoft
            ? Visibility.Visible
            : Visibility.Collapsed;
        AppleMenuBar.Visibility = standard == MenuBarStandard.Apple
            ? Visibility.Visible
            : Visibility.Collapsed;

        bool isMicrosoft = standard == MenuBarStandard.Microsoft;
        ToolTipService.SetToolTip(PagePager, isMicrosoft
            ? "当前页码 · 点击左右箭头翻页，或输入页码按 Enter 跳转 (Ctrl+G)"
            : "当前页码 · 点击左右箭头翻页，或输入页码按 Enter 跳转 (Ctrl+Alt+G)");
        MsMenuHelpStandardMicrosoft.IsChecked = isMicrosoft;
        MsMenuHelpStandardApple.IsChecked = !isMicrosoft;
        AppleMenuHelpStandardMicrosoft.IsChecked = isMicrosoft;
        AppleMenuHelpStandardApple.IsChecked = !isMicrosoft;

        if (_isInitialized && !_isDisposed)
            RefreshAllMenuStates();
    }

    private void MenuBarStandard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag })
            return;

        MenuBarStandard target = string.Equals(tag, "apple", StringComparison.OrdinalIgnoreCase)
            ? MenuBarStandard.Apple
            : MenuBarStandard.Microsoft;

        bool isMicrosoft = _menuBarStandard == MenuBarStandard.Microsoft;
        MsMenuHelpStandardMicrosoft.IsChecked = isMicrosoft;
        MsMenuHelpStandardApple.IsChecked = !isMicrosoft;
        AppleMenuHelpStandardMicrosoft.IsChecked = isMicrosoft;
        AppleMenuHelpStandardApple.IsChecked = !isMicrosoft;

        if (target == _menuBarStandard)
            return;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isDisposed) return;
            if (Application.Current is App app)
                app.SetGlobalMenuBarStandard(target);
            else if (OwnerWindow is not null)
                OwnerWindow.SetMenuBarStandard(target);
            else
                SyncMenuBarStandard(target);
        });
    }

    private void AppMenuBar_GettingFocus(UIElement sender, GettingFocusEventArgs args)
        => RefreshAllMenuStates();

    private void RefreshAllMenuStates()
    {
        if (_isDisposed || !_isInitialized) return;
        UpdateModeButtons();
        UpdatePageChrome();
        UpdateZoomChrome();
        UpdateSidebarChrome();
        UpdateInvertColorsChrome();
        UpdateAnnotationMenuChrome();

        bool isFull = OwnerWindow?.IsFullScreen == true;
        MsMenuViewFullScreen.IsChecked = isFull;
        AppleMenuViewToggleFullScreen.Text = isFull ? "退出全屏幕" : "进入全屏幕";

        UpdateInspectorChrome();
        RefreshWindowMenuItems();
    }

    private void WindowMenuBarItem_PointerEntered(object sender, PointerRoutedEventArgs e)
        => RefreshWindowMenuItems();

    private void RefreshWindowMenuItems()
    {
        if (_isDisposed) return;

        MainWindow? window = OwnerWindow;
        int tabCount = window?.TabCount ?? 1;
        bool canMultiTab = tabCount > 1;
        bool canCloseRight = window?.CanCloseTabsToRightFor(this) == true;

        MsMenuWindowMoveTabToNewWindow.IsEnabled = canMultiTab;
        MsMenuWindowNextTab.IsEnabled = canMultiTab;
        MsMenuWindowPrevTab.IsEnabled = canMultiTab;
        MsMenuWindowCloseOthers.IsEnabled = canMultiTab;
        MsMenuWindowCloseRight.IsEnabled = canCloseRight;

        AppleMenuWindowMinimize.IsEnabled = window?.CanMinimize == true;
        AppleMenuWindowMoveTabToNewWindow.IsEnabled = canMultiTab;
        AppleMenuWindowNextTab.IsEnabled = canMultiTab;
        AppleMenuWindowPrevTab.IsEnabled = canMultiTab;
        AppleMenuWindowCloseOthers.IsEnabled = canMultiTab;

        ClearDynamicMenuItemsAfter(MsWindowMenuBarItem, MsMenuWindowTabListSeparator);
        ClearDynamicMenuItemsAfter(AppleWindowMenuBarItem, AppleMenuWindowTabListSeparator);

        IReadOnlyList<MainWindow> allWindows = Application.Current is App
            ? App.OpenWindows
            : Array.Empty<MainWindow>();
        if (allWindows.Count == 0 && window is not null)
            allWindows = new[] { window };

        AppleMenuWindowBringAllToFront.IsEnabled = allWindows.Count > 1;
        if (allWindows.Count == 0)
            return;

        bool multiWindow = allWindows.Count > 1;
        int displayNumber = 0;
        string msTabListGroup = $"{_radioScope}.MsWinTabs";

        for (int winIdx = 0; winIdx < allWindows.Count; winIdx++)
        {
            MainWindow candidateWin = allWindows[winIdx];
            if (candidateWin.IsClosed)
                continue;

            bool isCurrentWin = ReferenceEquals(candidateWin, window);
            IReadOnlyList<(int Index, MainPage Page, bool IsSelected)> entries = candidateWin.GetOpenTabEntries();
            bool winHasAnyPdf = entries.Any(e => e.Page.HasDocument);

            foreach (var entry in entries)
            {
                MainPage targetPage = entry.Page;
                bool isThisPage = ReferenceEquals(targetPage, this);

                if (multiWindow && !targetPage.HasDocument && !isThisPage && (winHasAnyPdf || !entry.IsSelected))
                    continue;

                displayNumber++;
                string suffix = multiWindow
                    ? (isCurrentWin ? $"  [窗口 {winIdx + 1} · 当前]" : $"  [窗口 {winIdx + 1}]")
                    : string.Empty;
                string label = $"{displayNumber}. {targetPage.TabTitle}{suffix}";

                MainWindow capturedWin = candidateWin;
                MainPage capturedPage = targetPage;

                var msItem = new RadioMenuFlyoutItem
                {
                    Text = label,
                    GroupName = msTabListGroup,
                    IsChecked = isThisPage
                };
                if (displayNumber <= 9)
                    msItem.AccessKey = displayNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(targetPage.TabToolTip))
                    ToolTipService.SetToolTip(msItem, targetPage.TabToolTip);
                msItem.Click += (_, _) => capturedWin.ActivateAndSelectPage(capturedPage);
                MsWindowMenuBarItem.Items.Add(msItem);

                var appleItem = new ToggleMenuFlyoutItem
                {
                    Text = label,
                    IsChecked = isThisPage
                };
                if (!string.IsNullOrEmpty(targetPage.TabToolTip))
                    ToolTipService.SetToolTip(appleItem, targetPage.TabToolTip);
                appleItem.Click += (_, _) => capturedWin.ActivateAndSelectPage(capturedPage);
                AppleWindowMenuBarItem.Items.Add(appleItem);
            }
        }

        static void ClearDynamicMenuItemsAfter(MenuBarItem menuBarItem, MenuFlyoutSeparator separator)
        {
            int sepIdx = menuBarItem.Items.IndexOf(separator);
            if (sepIdx >= 0)
            {
                for (int i = menuBarItem.Items.Count - 1; i > sepIdx; i--)
                    menuBarItem.Items.RemoveAt(i);
            }
        }
    }

    private static void EnsureMenuAcceleratorHintsVisible(MenuBar menuBar)
    {
        foreach (MenuBarItem barItem in menuBar.Items)
            AttachMenuAcceleratorHints(barItem.Items);
    }

    internal static void AttachMenuAcceleratorHints(IList<MenuFlyoutItemBase> items)
    {
        foreach (MenuFlyoutItemBase item in items)
        {
            if (item is MenuFlyoutSubItem sub)
            {
                AttachMenuAcceleratorHints(sub.Items);
            }
            else if (item is MenuFlyoutItem flyoutItem &&
                     !string.IsNullOrWhiteSpace(flyoutItem.KeyboardAcceleratorTextOverride) &&
                     flyoutItem.KeyboardAccelerators.Count == 0)
            {
                var placeholder = new KeyboardAccelerator
                {
                    Key = VirtualKey.F24,
                    Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu | VirtualKeyModifiers.Shift
                };
                placeholder.Invoked += static (_, args) => args.Handled = true;
                flyoutItem.KeyboardAccelerators.Add(placeholder);
            }
        }
    }

    private void MenuFileNewWindow_Click(object sender, RoutedEventArgs e)
        => App.CurrentApp.CreateAndActivateWindow(cascadeFrom: OwnerWindow);

    private void MenuFileNewTab_Click(object sender, RoutedEventArgs e)
        => OwnerWindow?.CreateNewEmptyTab();

    private void MenuFileCloseWindow_Click(object sender, RoutedEventArgs e)
        => OwnerWindow?.Close();

    private void MenuFileCloseTab_Click(object sender, RoutedEventArgs e)
    {
        if (CloseTabRequested is not null)
            CloseTabRequested.Invoke(this);
        else if (_document is not null)
            CloseCurrentDocument();
    }

    private async void MenuFileCloseDocument_Click(object sender, RoutedEventArgs e)
    {
        try { await CloseDocumentToEmptyStateAsync(); }
        catch (Exception ex) { ShowError("无法关闭文档", ex.Message); }
    }

    private async void MenuFileSave_Click(object sender, RoutedEventArgs e)
    {
        try { await SaveDocumentAsync(saveAs: false); }
        catch (Exception ex) { ShowError("保存失败", ex.Message); }
    }

    private async void MenuFileSaveAs_Click(object sender, RoutedEventArgs e)
    {
        try { await SaveDocumentAsync(saveAs: true); }
        catch (Exception ex) { ShowError("另存为失败", ex.Message); }
    }

    private void MenuFileRevealInExplorer_Click(object sender, RoutedEventArgs e)
        => RevealCurrentDocumentInExplorer();

    public void RevealCurrentDocumentInExplorer()
    {
        if (_document is null || string.IsNullOrWhiteSpace(_document.FilePath))
            return;

        try
        {
            string fullPath = Path.GetFullPath(_document.FilePath).Replace('/', '\\');
            bool fileExists = File.Exists(fullPath);
            string? parentDir = Path.GetDirectoryName(fullPath);

            if (!fileExists && (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir)))
            {
                ShowError("无法在文件资源管理器中显示", $"找不到文件或所在目录：{fullPath}");
                return;
            }

            if (fileExists)
            {
                IntPtr pidl = ILCreateFromPathW(fullPath);
                if (pidl != IntPtr.Zero)
                {
                    try
                    {
                        int hr = SHOpenFolderAndSelectItems(pidl, 0, null, 0);
                        if (hr >= 0)
                            return;
                    }
                    finally
                    {
                        ILFree(pidl);
                    }
                }
            }

            string explorerExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "explorer.exe");
            if (!File.Exists(explorerExe))
                explorerExe = "explorer.exe";

            string arguments = fileExists ? $"/select,\"{fullPath}\"" : $"\"{parentDir}\"";
            Process.Start(new ProcessStartInfo
            {
                FileName = explorerExe,
                Arguments = arguments,
                UseShellExecute = false
            });
        }
        catch (Exception ex)
        {
            ShowError("无法在文件资源管理器中显示", ex.Message);
        }
    }

    private void MenuFileDocInfo_Click(object sender, RoutedEventArgs e)
        => SetInspectorVisible(true);

    private void MenuToggleInspector_Click(object sender, RoutedEventArgs e)
        => ToggleInspectorPane();

    private void TopInspectorButton_Click(object sender, RoutedEventArgs e)
        => SetInspectorVisible(TopInspectorButton.IsChecked == true);

    private void InspectorCloseButton_Click(object sender, RoutedEventArgs e)
        => SetInspectorVisible(false);

    private void InspectorSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (InspectorContentScroller is null)
            return;

        if (sender.SelectedItem?.Tag is string tag && int.TryParse(tag, out int idx))
            SelectInspectorTab(idx);
    }

    private void InspectorOpenAnnotationsPaneLink_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarVisible(true);
        SetSidebarTab(SidebarTab.Annotations, fromUser: true);
    }

    private async void InspectorCopyPathButton_Click(object sender, RoutedEventArgs e)
    {
        if (_document is null || string.IsNullOrWhiteSpace(_document.FilePath))
            return;

        var package = new DataPackage();
        package.SetText(_document.FilePath);
        Clipboard.SetContent(package);

        int seq = ++_copyPathFeedbackSeq;
        InspectorCopyPathLabel.Text = "已复制";
        InspectorCopyPathIcon.Glyph = "\uE73E";
        AutomationProperties.SetName(InspectorCopyPathButton, "已复制路径");
        try
        {
            await Task.Delay(1500);
            if (!_isDisposed && seq == _copyPathFeedbackSeq)
            {
                InspectorCopyPathLabel.Text = "复制路径";
                InspectorCopyPathIcon.Glyph = "\uE8C8";
                AutomationProperties.SetName(InspectorCopyPathButton, "复制路径");
            }
        }
        catch
        {
            // Ignore transient UI cleanup errors.
        }
    }

    private async void MenuFileExit_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
            await app.RequestExitAllWindowsAsync();
        else
            OwnerWindow?.Close();
    }

    private async void MenuEditUndo_Click(object sender, RoutedEventArgs e)
    {
        try { await UndoAnnotationAsync(); }
        catch (Exception ex) { ShowError("撤销批注失败", ex.Message); }
    }

    private async void MenuEditRedo_Click(object sender, RoutedEventArgs e)
    {
        try { await RedoAnnotationAsync(); }
        catch (Exception ex) { ShowError("重做批注失败", ex.Message); }
    }

    private async void MenuEditCopy_Click(object sender, RoutedEventArgs e)
    {
        try { await CopySelectionToClipboardAsync(); }
        catch (Exception ex) { ShowError("无法复制选中文本", ex.Message); }
    }

    private async void MenuEditSelectAll_Click(object sender, RoutedEventArgs e)
    {
        try { await SelectAllOnCurrentPageAsync(); }
        catch (Exception ex) { ShowError("无法全选本页文本", ex.Message); }
    }

    private void MenuEditClearSelection_Click(object sender, RoutedEventArgs e)
        => ClearTextSelection();

    private void MenuEditFind_Click(object sender, RoutedEventArgs e)
        => OpenSidebarSearch();

    private void TopNavigationButton_Click(object sender, RoutedEventArgs e)
        => SetSidebarVisible(TopNavigationButton.IsChecked == true);

    private void SidebarCloseButton_Click(object sender, RoutedEventArgs e)
        => SetSidebarVisible(false);

    private void SidebarSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressSidebarSelectorSync || SidebarContentHost is null || !_isInitialized)
            return;

        if (sender.SelectedItem?.Tag is string tag)
        {
            SidebarTab target = tag switch
            {
                "thumbnails" => SidebarTab.Thumbnails,
                "annotations" => SidebarTab.Annotations,
                "search" => SidebarTab.Search,
                _ => SidebarTab.Outline
            };
            if (_sidebarTab != target)
                SetSidebarTab(target, fromUser: true);
        }
    }

    private async void MenuEditUseSelectionForFind_Click(object sender, RoutedEventArgs e)
    {
        try { await UseSelectionForFindAsync(); }
        catch (Exception ex) { ShowError("无法查找所选内容", ex.Message); }
    }

    private void MenuViewShowSidebar_Click(object sender, RoutedEventArgs e)
        => ToggleSidebar();

    private void MenuViewSidebarTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag })
        {
            SidebarTab target = tag switch
            {
                "thumbnails" => SidebarTab.Thumbnails,
                "annotations" => SidebarTab.Annotations,
                "search" => SidebarTab.Search,
                _ => SidebarTab.Outline
            };
            SetSidebarVisible(true);
            SetSidebarTab(target, fromUser: true);
        }
        UpdateSidebarChrome();
    }

    private async void MenuViewShowAnnotations_Click(object sender, RoutedEventArgs e)
    {
        try { await SetShowAnnotationsOnPageAsync(!_showAnnotationsOnPage); }
        catch (Exception ex) { ShowError("无法切换批注显示", ex.Message); }
    }

    private async void MenuAnnotHighlight_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selectedRanges.Count > 0)
                await ApplySelectionMarkupAsync(PdfAnnotationSubtypes.Highlight);
            else
                SetAnnotationToolMode(_annotToolMode == AnnotationToolMode.AutoHighlight ? AnnotationToolMode.None : AnnotationToolMode.AutoHighlight);
        }
        catch (Exception ex) { ShowError("添加高亮失败", ex.Message); }
    }

    private async void MenuAnnotUnderline_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selectedRanges.Count > 0)
                await ApplySelectionMarkupAsync(PdfAnnotationSubtypes.Underline);
            else
                SetAnnotationToolMode(_annotToolMode == AnnotationToolMode.AutoUnderline ? AnnotationToolMode.None : AnnotationToolMode.AutoUnderline);
        }
        catch (Exception ex) { ShowError("添加下划线失败", ex.Message); }
    }

    private async void MenuAnnotStrikeOut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selectedRanges.Count > 0)
                await ApplySelectionMarkupAsync(PdfAnnotationSubtypes.StrikeOut);
            else
                SetAnnotationToolMode(_annotToolMode == AnnotationToolMode.AutoStrikeOut ? AnnotationToolMode.None : AnnotationToolMode.AutoStrikeOut);
        }
        catch (Exception ex) { ShowError("添加删除线失败", ex.Message); }
    }

    private async void MenuAnnotHighlightWithNote_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selectedRanges.Count > 0)
                await ApplySelectionMarkupAsync(PdfAnnotationSubtypes.Highlight, openNoteEditorAfter: true);
            else
                SetAnnotationToolMode(AnnotationToolMode.PlaceSingleSticky);
        }
        catch (Exception ex) { ShowError("添加批注失败", ex.Message); }
    }

    private void MenuAnnotPlaceNote_Click(object sender, RoutedEventArgs e)
    {
        SetAnnotationToolMode(_annotToolMode is AnnotationToolMode.PlaceSingleSticky or AnnotationToolMode.PlaceContinuousSticky
            ? AnnotationToolMode.None
            : AnnotationToolMode.PlaceSingleSticky);
    }

    private void MenuAnnotColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag })
        {
            _annotColorPreset = tag switch
            {
                "green" => AnnotationColorPreset.Green,
                "blue" => AnnotationColorPreset.Blue,
                "pink" => AnnotationColorPreset.Pink,
                "purple" => AnnotationColorPreset.Purple,
                _ => AnnotationColorPreset.Yellow
            };
        }
        UpdateAnnotationMenuChrome();
    }

    private void MenuAnnotToolMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag })
        {
            AnnotationToolMode target = tag switch
            {
                "highlight" => AnnotationToolMode.AutoHighlight,
                "underline" => AnnotationToolMode.AutoUnderline,
                "strikeout" => AnnotationToolMode.AutoStrikeOut,
                "single-sticky" => AnnotationToolMode.PlaceSingleSticky,
                "sticky" => AnnotationToolMode.PlaceContinuousSticky,
                _ => AnnotationToolMode.None
            };
            SetAnnotationToolMode(target);
        }
        else
        {
            UpdateAnnotationMenuChrome();
        }
    }

    private void ExitAnnotationModeButton_Click(object sender, RoutedEventArgs e)
        => SetAnnotationToolMode(AnnotationToolMode.None);

    private async void MenuViewMode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not FrameworkElement { Tag: string tag } || ParseMode(tag) is not ViewMode mode)
                return;

            if (_document is null)
            {
                _viewMode = mode;
                UpdateModeButtons();
                return;
            }

            if (mode == _viewMode)
            {
                UpdateModeButtons();
                return;
            }

            await SwitchViewModeAsync(mode);
        }
        catch (Exception ex)
        {
            ShowError("无法切换视图", ex.Message);
            UpdateModeButtons();
        }
    }

    private async void MenuViewCoverAlone_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _coverPageAlone = !_coverPageAlone;
            UpdateModeButtons();
            if (_document is null) return;

            if (_viewMode == ViewMode.DoubleContinuous)
            {
                (int page, double ratio) anchor = CaptureAnchor();
                ApplyContinuousLayout(force: true);
                UpdatePageChrome();
                await RestoreAnchorAsync(anchor.page, anchor.ratio, animate: false);
            }
            else if (_viewMode == ViewMode.Double)
            {
                await RenderPagedAsync();
            }
        }
        catch (Exception ex)
        {
            ShowError("无法切换封面设置", ex.Message);
        }
    }

    private async void MenuViewActualSize_Click(object sender, RoutedEventArgs e)
    {
        try { await ApplyZoomAsync(PageZoomMode.ActualSize, 1.0); }
        catch (Exception ex) { ShowError("无法应用实际大小", ex.Message); }
        finally { UpdateZoomChrome(); }
    }

    private async void MenuViewFit_Click(object sender, RoutedEventArgs e)
    {
        try { await ApplyZoomAsync(PageZoomMode.Fit, 1.0); }
        catch (Exception ex) { ShowError("无法应用适合窗口", ex.Message); }
        finally { UpdateZoomChrome(); }
    }

    private async void MenuViewFitPage_Click(object sender, RoutedEventArgs e)
    {
        try { await ApplyZoomAsync(PageZoomMode.FitPage, 1.0); }
        catch (Exception ex) { ShowError("无法应用适合整页", ex.Message); }
        finally { UpdateZoomChrome(); }
    }

    private async void MenuViewFitWidth_Click(object sender, RoutedEventArgs e)
    {
        try { await ApplyZoomAsync(PageZoomMode.FitWidth, 1.0); }
        catch (Exception ex) { ShowError("无法应用适合宽度", ex.Message); }
        finally { UpdateZoomChrome(); }
    }

    private void MenuThemeSystem_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
            app.SetGlobalThemePreference(ReaderThemePreference.System);
        else if (OwnerWindow is not null)
            OwnerWindow.SetThemePreference(ReaderThemePreference.System);
        else
            SyncThemeChrome(ReaderThemePreference.System, ActualTheme == ElementTheme.Dark);
    }

    private void MenuThemeLight_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
            app.SetGlobalThemePreference(ReaderThemePreference.Light);
        else if (OwnerWindow is not null)
            OwnerWindow.SetThemePreference(ReaderThemePreference.Light);
        else
            SyncThemeChrome(ReaderThemePreference.Light, isEffectiveDark: false);
    }

    private void MenuThemeDark_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
            app.SetGlobalThemePreference(ReaderThemePreference.Dark);
        else if (OwnerWindow is not null)
            OwnerWindow.SetThemePreference(ReaderThemePreference.Dark);
        else
            SyncThemeChrome(ReaderThemePreference.Dark, isEffectiveDark: true);
    }

    private async void MenuInvertToggle_Click(object sender, RoutedEventArgs e)
    {
        try { await ToggleInvertPageColorsAsync(); }
        catch (Exception ex) { ShowError("无法切换护眼反色", ex.Message); }
    }

    private async void MenuInvertFollowApp_Click(object sender, RoutedEventArgs e)
    {
        try { await SetInvertFollowsAppThemeAsync(); }
        catch (Exception ex) { ShowError("无法切换护眼反色", ex.Message); }
        finally { UpdateInvertColorsChrome(); }
    }

    private async void MenuInvertOn_Click(object sender, RoutedEventArgs e)
    {
        try { await SetInvertPageColorsAsync(true, fromManualUserAction: true); }
        catch (Exception ex) { ShowError("无法切换护眼反色", ex.Message); }
        finally { UpdateInvertColorsChrome(); }
    }

    private async void MenuInvertOff_Click(object sender, RoutedEventArgs e)
    {
        try { await SetInvertPageColorsAsync(false, fromManualUserAction: true); }
        catch (Exception ex) { ShowError("无法切换护眼反色", ex.Message); }
        finally { UpdateInvertColorsChrome(); }
    }

    private void MenuViewFullScreen_Click(object sender, RoutedEventArgs e)
    {
        OwnerWindow?.ToggleFullScreen();
        bool isFull = OwnerWindow?.IsFullScreen == true;
        MsMenuViewFullScreen.IsChecked = isFull;
        AppleMenuViewToggleFullScreen.Text = isFull ? "退出全屏幕" : "进入全屏幕";
    }

    private async void MenuGoPageUp_Click(object sender, RoutedEventArgs e)
    {
        try { await StepScreenOrPageAsync(-1); }
        catch (Exception ex) { ShowError("无法向上翻屏", ex.Message); }
    }

    private async void MenuGoPageDown_Click(object sender, RoutedEventArgs e)
    {
        try { await StepScreenOrPageAsync(+1); }
        catch (Exception ex) { ShowError("无法向下翻屏", ex.Message); }
    }

    private async void MenuGoFirstPage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_document is not null)
                await NavigateWithHistoryAsync(0, 0.0, animate: false);
        }
        catch (Exception ex) { ShowError("无法跳转首页", ex.Message); }
    }

    private async void MenuGoLastPage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_document is not null)
                await NavigateWithHistoryAsync(_document.PageCount - 1, 0.0, animate: false);
        }
        catch (Exception ex) { ShowError("无法跳转末页", ex.Message); }
    }

    private void MenuGoToPage_Click(object sender, RoutedEventArgs e)
        => FocusGoToPageBox();

    private async void AppleMenuGoToPageDialog_Click(object sender, RoutedEventArgs e)
    {
        try { await ShowGoToPageDialogAsync(); }
        catch (Exception ex) { ShowError("无法前往页码", ex.Message); }
    }

    private async Task ShowGoToPageDialogAsync()
    {
        if (_document is null || _document.PageCount <= 0)
            return;

        int count = _document.PageCount;
        var numberBox = new NumberBox
        {
            Minimum = 1,
            Maximum = count,
            Value = Math.Clamp(_currentPage + 1, 1, count),
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            SmallChange = 1,
            LargeChange = 10
        };
        numberBox.Loaded += (_, _) =>
        {
            numberBox.Focus(FocusState.Keyboard);
            if (FindDescendant<TextBox>(numberBox) is TextBox innerTb)
                innerTb.SelectAll();
        };

        var panel = new StackPanel { Spacing = 8, Width = 280 };
        panel.Children.Add(new TextBlock
        {
            Text = $"输入页码 (1 – {count})：",
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"]
        });
        panel.Children.Add(numberBox);

        var dialog = new ContentDialog
        {
            Title = "前往页码",
            Content = panel,
            PrimaryButtonText = "好",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        ContentDialogResult result = await ShowExclusiveDialogResultAsync(dialog);
        if (result == ContentDialogResult.Primary && !double.IsNaN(numberBox.Value) && _document is not null)
        {
            int targetIdx = Math.Clamp((int)Math.Round(numberBox.Value), 1, _document.PageCount) - 1;
            await NavigateWithHistoryAsync(targetIdx, 0.0, animate: false);
        }
    }

    private void AppleMenuWindowMinimize_Click(object sender, RoutedEventArgs e)
        => OwnerWindow?.MinimizeWindow();

    private void AppleMenuWindowBringAllToFront_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
            app.BringAllWindowsToFront(OwnerWindow);
        else
            OwnerWindow?.BringToFront();
    }

    private void MenuWindowMoveTabToNewWindow_Click(object sender, RoutedEventArgs e)
    {
        if (OwnerWindow is MainWindow win)
            _ = win.MoveTabToNewWindowAsync(this);
    }

    private void MenuWindowNextTab_Click(object sender, RoutedEventArgs e)
        => OwnerWindow?.SelectNextTab();

    private void MenuWindowPrevTab_Click(object sender, RoutedEventArgs e)
        => OwnerWindow?.SelectPreviousTab();

    private void MenuWindowCloseOthers_Click(object sender, RoutedEventArgs e)
        => OwnerWindow?.CloseOtherTabsFor(this);

    private void MenuWindowCloseRight_Click(object sender, RoutedEventArgs e)
        => OwnerWindow?.CloseTabsToRightFor(this);

    private async void MenuHelpShortcuts_Click(object sender, RoutedEventArgs e)
    {
        try { await ShowShortcutsDialogAsync(); }
        catch (Exception ex) { ShowError("无法显示快捷键说明", ex.Message); }
    }

    private async void MenuHelpAbout_Click(object sender, RoutedEventArgs e)
    {
        try { await ShowAboutDialogAsync(); }
        catch (Exception ex) { ShowError("无法显示关于信息", ex.Message); }
    }

    private async Task<ContentDialogResult> ShowExclusiveDialogResultAsync(ContentDialog dialog)
    {
        if (_isDisposed || _activeDialog is not null || XamlRoot is null)
            return ContentDialogResult.None;

        dialog.XamlRoot = XamlRoot;
        dialog.RequestedTheme = ActualTheme;
        _activeDialog = dialog;
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            if (ReferenceEquals(_activeDialog, dialog))
                _activeDialog = null;
            DispatcherQueue.TryEnqueue(EnsureReaderFocus);
        }
    }

    private Task ShowExclusiveDialogAsync(ContentDialog dialog)
        => ShowExclusiveDialogResultAsync(dialog);

    private static void SetOptionalInspectorRow(FrameworkElement row, TextBlock valueBlock, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            row.Visibility = Visibility.Collapsed;
            valueBlock.Text = string.Empty;
        }
        else
        {
            valueBlock.Text = raw.Trim();
            row.Visibility = Visibility.Visible;
        }
    }

    private void UpdateInspectorContentHostVisibility()
    {
        if (InspectorEmptyPanel is null || InspectorContentScroller is null)
            return;

        if (_document is null)
        {
            InspectorEmptyPanel.Visibility = Visibility.Visible;
            InspectorContentScroller.Visibility = Visibility.Collapsed;
            return;
        }

        InspectorEmptyPanel.Visibility = Visibility.Collapsed;
        InspectorContentScroller.Visibility = Visibility.Visible;
        InspectorGeneralPanel.Visibility = _inspectorTabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        InspectorSecurityPanel.Visibility = _inspectorTabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        InspectorLayoutPanel.Visibility = _inspectorTabIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectInspectorTab(int index)
    {
        _inspectorTabIndex = Math.Clamp(index, 0, 2);
        UpdateInspectorContentHostVisibility();
        InspectorContentScroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void ToggleInspectorPane() => SetInspectorVisible(!_showInspector);

    private void SetInspectorVisible(bool visible)
    {
        if (_showInspector == visible)
        {
            if (visible)
                InspectorContentScroller.ChangeView(null, 0, null);
            UpdateInspectorChrome();
            return;
        }

        if (visible)
        {
            _preferInspectorInCompactWidth = true;
            double compactHostWidth = ReaderSplitView.ActualWidth;
            if (compactHostWidth > 0 && compactHostWidth < DualPaneInlineMinWidth && _showSidebar)
            {
                _showSidebar = false;
                UpdateSidebarChrome();
            }
        }

        _showInspector = visible;
        UpdateSplitViewAndStageChrome();
        UpdateInspectorChrome();
        if (visible)
        {
            RefreshInspectorStaticDocumentFields();
            RefreshInspectorLiveContextFields(force: true);
            PlayEntranceMicroAnimation(InspectorPane, 8f, 0f, startOpacity: 0.55, durationMs: 140);
        }
        if (_document is not null)
            RestartResizeTimer();
    }

    private void UpdateInspectorChrome()
    {
        bool isApple = _menuBarStandard == MenuBarStandard.Apple;
        string paneTitle = isApple ? "检查器" : "详细信息";
        MsMenuViewDetailsPane.IsChecked = _showInspector;
        MsMenuFileDocInfo.IsEnabled = _document is not null;
        AppleMenuToolsInspector.IsEnabled = true;
        AppleMenuToolsInspector.Text = _showInspector ? "隐藏检查器" : "显示检查器";
        TopInspectorButton.IsChecked = _showInspector;

        string tip = isApple ? "检查器 (Ctrl+I)" : "详细信息窗格 (Ctrl+I)";
        ToolTipService.SetToolTip(TopInspectorButton, tip);
        AutomationProperties.SetName(TopInspectorButton, paneTitle);

        if (InspectorHeaderTitleText is not null)
            InspectorHeaderTitleText.Text = paneTitle;
        if (InspectorCloseButton is not null)
        {
            AutomationProperties.SetName(InspectorCloseButton, $"关闭{paneTitle}");
            ToolTipService.SetToolTip(InspectorCloseButton, $"关闭{paneTitle} (Ctrl+I)");
        }
        if (InspectorOpenAnnotationsPaneLink is not null)
            InspectorOpenAnnotationsPaneLink.Content = isApple ? "在“高亮与笔记”中查看" : "在导航窗格中查看";
    }

    private void RefreshInspectorStaticDocumentFields()
    {
        _lastInspectorPage = -1;
        UpdateInspectorContentHostVisibility();
        if (_document is null || !_showInspector)
            return;

        string filePath = _document.FilePath;
        PdfDocumentMetadata meta = _document.Metadata;

        string? sizeLabel = null;
        string? localModLabel = null;
        try
        {
            var info = new FileInfo(filePath);
            if (info.Exists)
            {
                sizeLabel = FormatFileSize(info.Length);
                localModLabel = info.LastWriteTime.ToString("yyyy年M月d日 HH:mm", CultureInfo.InvariantCulture);
            }
        }
        catch
        {
            // Ignore transient file metadata errors.
        }

        // Tab 0: 常规
        InspectorFileNameText.Text = Path.GetFileName(filePath);
        InspectorDocSubtitleText.Text = string.IsNullOrEmpty(sizeLabel)
            ? $"PDF 文稿 · {_document.PageCount} 页"
            : $"PDF 文稿 · {sizeLabel} · {_document.PageCount} 页";

        SetOptionalInspectorRow(InspectorRowTitle, InspectorValTitle, meta.Title);
        SetOptionalInspectorRow(InspectorRowAuthor, InspectorValAuthor, meta.Author);
        SetOptionalInspectorRow(InspectorRowSubject, InspectorValSubject, meta.Subject);
        SetOptionalInspectorRow(InspectorRowKeywords, InspectorValKeywords, meta.Keywords);
        InspectorValPdfVersion.Text = $"PDF {meta.VersionNumberLabel}";
        InspectorValPageCount.Text = $"{_document.PageCount} 页";
        InspectorValOutline.Text = _outlineNodeCount > 0 ? $"{_outlineNodeCount} 项" : "无";
        RefreshInspectorAnnotationsSummary();
        SetOptionalInspectorRow(InspectorRowCreated, InspectorValCreated, meta.FormattedCreationDate);
        SetOptionalInspectorRow(InspectorRowModified, InspectorValModified, meta.FormattedModificationDate);

        string? dir = Path.GetDirectoryName(filePath);
        InspectorValDirectory.Text = string.IsNullOrWhiteSpace(dir) ? "未知" : dir;
        SetOptionalInspectorRow(InspectorRowLocalMod, InspectorValLocalMod, localModLabel);
        InspectorValCreator.Text = string.IsNullOrWhiteSpace(meta.Creator) ? "未提供" : meta.Creator.Trim();
        InspectorValProducer.Text = string.IsNullOrWhiteSpace(meta.Producer) ? "未提供" : meta.Producer.Trim();
        InspectorValFullPath.Text = filePath;

        // Tab 1: 安全
        InspectorSecurityStatusIcon.Glyph = meta.IsEncrypted ? "\uE72E" : "\uE785";
        InspectorSecuritySummaryText.Text = meta.IsEncrypted
            ? "此文档受密码或权限加密保护"
            : "此文档未加密，无密码限制";
        InspectorValEncrypted.Text = meta.IsEncrypted ? "已加密" : "未加密";
        string cipher = !meta.IsEncrypted
            ? "无"
            : meta.SecurityRevision >= 5
                ? "AES-256"
                : meta.SecurityRevision == 4
                    ? "128 位加密"
                    : "标准加密";
        InspectorValCipher.Text = cipher;

        bool encrypted = meta.IsEncrypted;
        uint p = meta.Permissions;
        InspectorValPermPrint.Text = !encrypted || (p & (1u << 2)) != 0 ? "允许" : "不允许";
        InspectorValPermCopy.Text = !encrypted || (p & (1u << 4)) != 0 ? "允许" : "不允许";
        InspectorValPermAnnot.Text = !encrypted || (p & (1u << 5)) != 0 ? "允许" : "不允许";
        InspectorValPermModify.Text = !encrypted || (p & (1u << 3)) != 0 ? "允许" : "不允许";
        InspectorValPermFillForm.Text = !encrypted || (p & (1u << 8)) != 0 ? "允许" : "不允许";
        InspectorValPermExtract.Text = !encrypted || (p & (1u << 9)) != 0 ? "允许" : "不允许";
    }

    private void RefreshInspectorLiveContextFields(bool force = false)
    {
        if (!_showInspector || _document is null || _document.PageCount <= 0)
            return;

        int currentIndex = Math.Clamp(_currentPage, 0, _document.PageCount - 1);
        double effectivePct = Math.Round(GetCurrentEffectiveZoomScale() * 100.0);
        string zoomLabel = _zoomMode switch
        {
            PageZoomMode.Fit => $"自动缩放 ({effectivePct:F0}%)",
            PageZoomMode.FitPage => $"整页 ({effectivePct:F0}%)",
            PageZoomMode.FitWidth => $"页宽 ({effectivePct:F0}%)",
            PageZoomMode.ActualSize => "100%",
            _ => $"{effectivePct:F0}%"
        };

        if (!force &&
            currentIndex == _lastInspectorPage &&
            _document.PageCount == _lastInspectorPageCount &&
            string.Equals(zoomLabel, _lastInspectorZoomLabel, StringComparison.Ordinal) &&
            _outlineNodeCount == _lastInspectorOutlineCount &&
            _allAnnotations.Count == _lastInspectorAnnotCount &&
            _hasUnsavedAnnotations == _lastInspectorUnsaved)
        {
            return;
        }

        bool annotDirty = force ||
            _allAnnotations.Count != _lastInspectorAnnotCount ||
            _hasUnsavedAnnotations != _lastInspectorUnsaved;

        _lastInspectorPage = currentIndex;
        _lastInspectorPageCount = _document.PageCount;
        _lastInspectorZoomLabel = zoomLabel;
        _lastInspectorOutlineCount = _outlineNodeCount;
        _lastInspectorAnnotCount = _allAnnotations.Count;
        _lastInspectorUnsaved = _hasUnsavedAnnotations;

        PdfPageInfo pageInfo = _document.Pages[currentIndex];
        double wMm = pageInfo.WidthPoints * 25.4 / 72.0;
        double hMm = pageInfo.HeightPoints * 25.4 / 72.0;
        double wCm = wMm / 10.0;
        double hCm = hMm / 10.0;
        double wIn = pageInfo.WidthPoints / 72.0;
        double hIn = pageInfo.HeightPoints / 72.0;
        (string presetName, string orientationLabel) = PdfPaperSizeClassifier.ClassifyPresetAndOrientation(
            pageInfo.WidthPoints, pageInfo.HeightPoints);

        // Tab 0 live fields
        InspectorValPageSize.Text = $"{wCm:F2} × {hCm:F2} 厘米 ({presetName})";
        InspectorValOutline.Text = _outlineNodeCount > 0 ? $"{_outlineNodeCount} 项" : "无";

        // Tab 2 live page units & zoom
        InspectorValUnitPage.Text = $"{currentIndex + 1} / {_document.PageCount}";
        InspectorValUnitPreset.Text = presetName;
        InspectorValUnitOrientation.Text = orientationLabel;
        InspectorValUnitZoom.Text = zoomLabel;
        InspectorValUnitCm.Text = $"{wCm:F2} × {hCm:F2} 厘米";
        InspectorValUnitMm.Text = $"{wMm:F1} × {hMm:F1} 毫米";
        InspectorValUnitInch.Text = $"{wIn:F2} × {hIn:F2} 英寸";
        InspectorValUnitPt.Text = $"{pageInfo.WidthPoints:F0} × {pageInfo.HeightPoints:F0} pt";

        if (annotDirty)
            RefreshInspectorAnnotationsSummary();
    }

    private void RefreshInspectorAnnotationsSummary()
    {
        int total = _allAnnotations.Count;
        int notes = 0;
        int markup = 0;
        for (int i = 0; i < total; i++)
        {
            if (_allAnnotations[i].IsStickyNote) notes++;
            else if (_allAnnotations[i].IsTextMarkup) markup++;
        }

        string summary;
        if (total == 0)
        {
            summary = _hasUnsavedAnnotations ? "无 · 未保存" : "无";
        }
        else if (markup > 0 && notes > 0)
        {
            summary = $"{total} 条（{markup} 处标记 · {notes} 条笔记）";
        }
        else if (markup > 0)
        {
            summary = $"{total} 条（{markup} 处标记）";
        }
        else if (notes > 0)
        {
            summary = $"{total} 条（{notes} 条笔记）";
        }
        else
        {
            summary = $"{total} 条";
        }

        if (total > 0 && _hasUnsavedAnnotations)
            summary += " · 未保存";

        InspectorValAnnotations.Text = summary;
        InspectorOpenAnnotationsPaneLink.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ShowShortcutsDialogAsync()
    {
        bool isApple = _menuBarStandard == MenuBarStandard.Apple;
        var panel = new StackPanel { Width = 420, Spacing = 12 };
        AddSection(panel, "文件、窗口与标签页", new (string, string)[]
        {
            ("Ctrl + N", "新建窗口"),
            ("Ctrl + T", "新建标签页"),
            ("Ctrl + O", "打开 PDF（可多选）"),
            ("Ctrl + S / Ctrl + Shift + S", isApple ? "存储 / 存储为 PDF" : "保存 / 另存为 PDF"),
            ("Ctrl + W / Ctrl + F4", "关闭当前标签页"),
            ("Ctrl + Shift + W", "关闭当前窗口"),
            ("Ctrl + I", isApple ? "显示或隐藏检查器" : "显示或隐藏详细信息窗格"),
            ("Ctrl + Tab / Ctrl + Shift + Tab", "切换标签页")
        });
        AddSection(panel, "编辑与查找", new (string, string)[]
        {
            (isApple ? "Ctrl + Z / Ctrl + Shift + Z" : "Ctrl + Z / Ctrl + Y", "撤销 / 重做批注"),
            ("Ctrl + C", "复制选中文本"),
            ("Ctrl + A", "全选当前页文本"),
            ("Ctrl + F", isApple ? "在边栏中查找文本" : "在导航窗格中搜索文本"),
            ("Ctrl + E", "使用所选内容查找"),
            (isApple ? "F3 / Shift + F3 (Ctrl + G)" : "F3 / Shift + F3", "查找下一个 / 上一个匹配"),
            ("Esc", "退出标注 / 取消选择 / 清空搜索 / 退出全屏")
        });
        AddSection(panel, "批注与笔记", new (string, string)[]
        {
            ("Ctrl + Shift + H", "高亮选中文本"),
            ("Ctrl + Shift + U", "为选中文本添加下划线"),
            ("Ctrl + Shift + K", "为选中文本添加删除线"),
            ("Ctrl + Alt + N", isApple ? "高亮并添加笔记" : "高亮并编辑笔记"),
            ("Ctrl + Shift + N", "点击页面放置便签批注"),
            ("Ctrl + Alt + A", "显示或隐藏页面批注")
        });
        AddSection(panel, isApple ? "显示与外观" : "查看与外观", new (string, string)[]
        {
            ("Ctrl + 1 / 2 / 3 / 4", "连续 / 单页 / 双页对开 / 双列"),
            ("Ctrl + Alt + 1", isApple ? "显示或隐藏边栏" : "显示或隐藏导航窗格"),
            ("Ctrl + Alt + 2 / 3 / 4", isApple ? "切换缩略图 / 内容目录 / 高亮与笔记" : "导航窗格：缩略图 / 目录 / 批注"),
            ("Ctrl + Alt + T", "循环切换软件主题"),
            ("Ctrl + Alt + I", "切换纸面护眼反色"),
            (isApple ? "Ctrl + Alt + F / F11" : "F11", "全屏显示（标签栏常驻）")
        });
        AddSection(panel, isApple ? "前往与导航" : "页面导航", isApple
            ? new (string, string)[]
            {
                ("Alt + ↑ / ↓", "上一页 / 下一页"),
                ("Space / Shift + Space", "向下一屏 / 向上一屏"),
                ("Ctrl + ↑ / ↓", "首页 / 末页"),
                ("Ctrl + [ / ]", "跳转历史后退 / 前进"),
                ("Ctrl + Alt + G", "前往页码…")
            }
            : new (string, string)[]
            {
                ("PageUp / PageDown", "上一屏 / 下一屏"),
                ("Space / Shift + Space", "向下一屏 / 向上一屏"),
                ("Home / End", "第一页 / 最后一页"),
                ("Alt + ← / →", "后退 / 前进"),
                ("Ctrl + G", "转到页码")
            });
        AddSection(panel, "缩放显示", new (string, string)[]
        {
            ("Ctrl + = / -", "放大 / 缩小"),
            ("Ctrl + 0", "实际大小 (100%)"),
            ("Ctrl + 9 / Ctrl + 8", "自动适合 / 整页 / 适宽"),
            ("Ctrl + 滚轮 / 双指捏合", "以屏幕中心为锚点平滑缩放")
        });

        var scroller = new ScrollViewer
        {
            MaxHeight = 460,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = panel
        };

        var dialog = new ContentDialog
        {
            Title = _menuBarStandard == MenuBarStandard.Apple
                ? "键盘快捷键（对齐 macOS 预览）"
                : "键盘快捷键",
            Content = scroller,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        await ShowExclusiveDialogAsync(dialog);

        void AddSection(StackPanel root, string heading, (string Key, string Desc)[] rows)
        {
            root.Children.Add(new TextBlock
            {
                Text = heading,
                Style = (Style)Resources["InspectorKeyTextStyle"],
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 4, 0, 0)
            });

            var grid = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(175) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Style captionStyle = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
            for (int i = 0; i < rows.Length; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var keyBlock = new TextBlock
                {
                    Text = rows[i].Key,
                    Style = captionStyle,
                    FontFamily = new FontFamily("Consolas")
                };
                var descBlock = new TextBlock
                {
                    Text = rows[i].Desc,
                    Style = captionStyle
                };
                Grid.SetRow(keyBlock, i);
                Grid.SetColumn(keyBlock, 0);
                Grid.SetRow(descBlock, i);
                Grid.SetColumn(descBlock, 1);
                grid.Children.Add(keyBlock);
                grid.Children.Add(descBlock);
            }

            root.Children.Add(grid);
        }
    }

    private async Task ShowAboutDialogAsync()
    {
        var titleStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 4
        };
        titleStack.Children.Add(new TextBlock
        {
            Text = "Luma PDF",
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = "版本 1.2.0（WinUI 3 + PDFium）",
            Style = (Style)Resources["InspectorKeyTextStyle"]
        });

        var headerPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        string aboutIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png");
        if (File.Exists(aboutIconPath))
        {
            headerPanel.Children.Add(new Image
            {
                Width = 48,
                Height = 48,
                Source = new BitmapImage(new Uri(aboutIconPath))
            });
        }
        headerPanel.Children.Add(titleStack);

        var stack = new StackPanel { Spacing = 12, Width = 370 };
        stack.Children.Add(headerPanel);
        stack.Children.Add(new TextBlock
        {
            Text = "面向论文与课件阅读的 Windows 11 原生多标签 PDF 阅读器：支持渐进式切片渲染、自动目录识别、文字矢量全文检索、批注编辑与保存、屏幕中心锚定与触摸板双指捏合缩放，以及跟随系统主题与护眼反色联动。",
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap
        });

        var dialog = new ContentDialog
        {
            Title = "关于 Luma PDF",
            Content = stack,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        await ShowExclusiveDialogAsync(dialog);
    }

    private Task ToggleInvertPageColorsAsync()
        => SetInvertPageColorsAsync(!_invertPageColors, fromManualUserAction: true);

    private Task SetInvertFollowsAppThemeAsync()
    {
        _invertFollowsAppTheme = true;
        UpdateInvertColorsChrome();
        return SetInvertPageColorsAsync(_effectiveAppDark, fromManualUserAction: false);
    }

    private async Task SetInvertPageColorsAsync(bool invert, bool fromManualUserAction)
    {
        if (fromManualUserAction)
            _invertFollowsAppTheme = false;

        if (_invertPageColors == invert)
        {
            UpdateInvertColorsChrome();
            return;
        }

        _invertPageColors = invert;
        UpdateInvertColorsChrome();

        _thumbEpoch++;
        _thumbQueue.Clear();
        _thumbInflight.Clear();
        ClearAllThumbnailSources();

        foreach (PdfPageSurface surface in _activeSurfaces)
            surface.PageVm?.ClearTile();

        _layoutEpoch++;
        _pagedEpoch++;
        _tileEpoch++;
        _renderQueue.Clear();
        _inflight.Clear();
        _failedPages.Clear();
        _errorShownForEpoch = false;
        ClearPageSourcesKeeping(keepA: -1, keepB: -1);
        ClearAllContinuousPageSources();

        if (!IsLoaded || Stage.ActualWidth <= 1)
        {
            if (_document is not null)
                _pendingThemeRenderRefresh = true;
            return;
        }

        _pendingThemeRenderRefresh = false;
        if (_document is not null)
        {
            RefreshThumbnailWindow();
            await RefreshThemeRenderingAsync();
        }
    }

    private async Task RefreshThemeRenderingAsync()
    {
        if (_document is null) return;

        foreach (PdfPageSurface surface in _activeSurfaces)
            surface.PageVm?.ClearTile();

        if (IsContinuousActive)
        {
            _layoutEpoch++;
            _tileEpoch++;
            _renderQueue.Clear();
            _inflight.Clear();
            _failedPages.Clear();
            _errorShownForEpoch = false;
            ClearAllContinuousPageSources();
            UpdatePageChrome();
            HandleScrollChanged();
            ScheduleDetailTileRefresh();
        }
        else
        {
            ClearPageSourcesKeeping(keepA: -1, keepB: -1);
            await RenderPagedAsync(clearExistingSources: true, resetScroll: false);
        }
    }

    // ---------------------------------------------------------------------
    // Opening a document
    // ---------------------------------------------------------------------

    private async void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                ViewMode = PickerViewMode.List
            };
            picker.FileTypeFilter.Add(".pdf");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(OwnerWindow!));
            IReadOnlyList<Windows.Storage.StorageFile> files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;

            var paths = files
                .Select(f => f.Path)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToArray();
            if (paths.Length == 0) return;

            if (OpenFilesRequested is not null)
                await OpenFilesRequested.Invoke(this, paths);
            else
                await OpenDocumentAsync(paths[0]);
        }
        catch (Exception ex)
        {
            ShowError("无法打开文件选择器", ex.Message);
        }
    }

    private async Task<bool> OpenDocumentAsync(string path)
    {
        if (!File.Exists(path))
        {
            ShowError("无法打开 PDF", $"找不到文件：{path}");
            return false;
        }
        if (!await ConfirmCanCloseAsync())
            return false;

        int request = ++_openRequestId;
        _layoutEpoch++;
        _pagedEpoch++;
        _thumbEpoch++;
        _tileEpoch++;
        _interactiveEpoch++;
        _searchEpoch++;
        _renderQueue.Clear();
        _thumbQueue.Clear();
        if (IsContinuousActive)
            TrimReadyPages(maxPages: 2, maxBytes: 32L * 1024 * 1024);

        SetBusy(true, "正在打开文档…");
        PdfiumDocument document;
        try
        {
            document = await Task.Run(() => new PdfiumDocument(path));
        }
        catch (Exception ex)
        {
            if (request == _openRequestId)
            {
                SetBusy(false);
                ShowError("无法打开 PDF", ex.Message);
            }
            return false;
        }

        if (request != _openRequestId)
        {
            document.Dispose();
            return false;
        }

        try
        {
            CommitDocument(path, document);

            if (IsContinuousActive)
            {
                ContinuousScroller.Visibility = Visibility.Visible;
                PagedHost.Visibility = Visibility.Collapsed;
                ApplyContinuousLayout(force: true);
                UpdatePageChrome();
                await RestoreAnchorAsync(0, 0, animate: false);
            }
            else
            {
                ContinuousScroller.Visibility = Visibility.Collapsed;
                PagedHost.Visibility = Visibility.Visible;
                await RenderPagedAsync(clearExistingSources: true, resetScroll: true);
            }

            RefreshThumbnailWindow();
            SyncSidebarSelectionToCurrentPage(scrollIntoView: true);
            SyncScrollerOpticalZoomLimits();
            SetBusy(false);
            PlayEntranceMicroAnimation(
                IsContinuousActive ? ContinuousScroller : PagedHost,
                0f,
                8f,
                startOpacity: 0.25,
                durationMs: 185);
            EnsureReaderFocus();
            return true;
        }
        catch (Exception ex)
        {
            document.Dispose();
            if (ReferenceEquals(_document, document))
                _document = null;
            SetBusy(false);
            ResetToEmptyDocumentUi();
            ShowError("无法打开 PDF", ex.Message);
            return false;
        }
    }

    private void CommitDocument(string path, PdfiumDocument document)
    {
        _layoutEpoch++;
        _pagedEpoch++;
        _thumbEpoch++;
        _tileEpoch++;
        _interactiveEpoch++;
        _searchEpoch++;
        _annotListEpoch++;
        _renderQueue.Clear();
        _thumbQueue.Clear();
        _inflight.Clear();
        _thumbInflight.Clear();
        _interactiveLoading.Clear();
        _interactiveCacheOrder.Clear();
        _failedPages.Clear();
        _renderTimes.Clear();
        _errorShownForEpoch = false;
        _continuousLayoutValid = false;
        _layoutStageWidth = 0;
        _layoutStageHeight = 0;
        _layoutRasterScale = -1;
        _zoomMode = PageZoomMode.Fit;
        _zoomFactor = 1.0;
        _layoutZoomMode = PageZoomMode.Fit;
        _layoutZoomFactor = -1;
        _isOpticalPinchActive = false;
        _isCommittingOpticalZoom = false;
        _pinchBaseZoomScale = 1.0;
        _pagedLayoutLeftWidth = _pagedLayoutLeftHeight = _pagedLayoutRightWidth = _pagedLayoutRightHeight = 0;
        ResetOpticalZoomIfNeeded();
        _currentPage = 0;
        _selectedThumbPage = -1;
        _activeSearchMatchIndex = -1;
        _visibleFirst = _visibleLast = _visibleStart = _visibleEnd = 0;
        _thumbVisibleStart = _thumbVisibleEnd = 0;
        _wheelRemainder = 0;
        _backStack.Clear();
        _forwardStack.Clear();
        _searchMatches.Clear();
        _searchRectsByPage.Clear();
        _allAnnotations.Clear();
        ResetAnnotationHistory();
        SetAnnotationToolMode(AnnotationToolMode.None);
        _selectedRanges.Clear();
        _selectionAnchor = (-1, -1);
        _selectionFocus = (-1, -1);
        _isPointerPressedOnPage = false;
        _isDraggingSelection = false;
        _capturedSurface = null;
        AnnotationsList.ItemsSource = null;
        ResetSearchStateUi();

        _document?.Dispose();
        _document = document;
        _rasterScale = XamlRoot?.RasterizationScale ?? 1.0;

        _coverPageAlone = !IsLandscapeDocument(document);
        _layoutCoverPageAlone = _coverPageAlone;
        _layoutViewMode = _viewMode;
        UpdateModeButtons();

        ClearAllContinuousPageSources();
        ClearAllThumbnailSources();
        Repeater.ItemsSource = null;
        SpreadRepeater.ItemsSource = null;
        ThumbnailRepeater.ItemsSource = null;
        _pages.Clear();
        _pages.Capacity = Math.Max(_pages.Capacity, document.PageCount);
        _spreadRows.Clear();
        _thumbnails.Clear();
        _pageTops.Clear();
        _pageBottoms.Clear();
        _thumbTops.Clear();
        _thumbBottoms.Clear();
        LeftPageSurface.DataContext = null;
        RightPageSurface.DataContext = null;

        foreach (PdfPageInfo info in document.Pages)
        {
            var pageVm = new PdfPageVm(info.Index);
            pageVm.SetShowAnnotations(_showAnnotationsOnPage);
            _pages.Add(pageVm);
        }

        EmptyState.Visibility = Visibility.Collapsed;
        ErrorBar.IsOpen = false;
        TabMetadataChanged?.Invoke(this);

        BuildOutline(document.Outline, document.OutlineNodeCount, document.OutlineSource);
        BuildThumbnails(document);

        if (document.OutlineNodeCount == 0 ||
            (!_userChoseSidebarTab && document.OutlineSource == PdfOutlineSource.Bookmarks && HasMostlyGenericSlideBookmarks(document.Outline)))
        {
            SetSidebarTab(SidebarTab.Thumbnails, fromUser: false);
        }
        else if (!_userChoseSidebarTab)
        {
            SetSidebarTab(SidebarTab.Outline, fromUser: false);
        }
        else
        {
            UpdateSidebarChrome();
        }

        UpdatePageChrome();
        UpdateZoomChrome();
        UpdateEditAndSearchMenuChrome();
        UpdateAnnotationMenuChrome();
        RefreshInspectorStaticDocumentFields();
        RefreshInspectorLiveContextFields(force: true);
        _ = LoadAllAnnotationsAsync();
    }

    private static bool IsLandscapeDocument(PdfiumDocument document)
    {
        if (document.PageCount == 0) return false;
        int landscape = 0;
        foreach (PdfPageInfo page in document.Pages)
        {
            if (page.WidthPoints > page.HeightPoints * 1.15f)
                landscape++;
        }
        return landscape * 2 >= document.PageCount;
    }

    private static bool HasMostlyGenericSlideBookmarks(IReadOnlyList<PdfOutlineNode> roots)
    {
        if (roots.Count < 3) return false;
        int generic = 0;
        foreach (PdfOutlineNode node in roots)
        {
            string title = node.Title.Trim();
            if (Regex.IsMatch(title, @"^(?:Slide|幻灯片)\s*\d+$", RegexOptions.IgnoreCase))
                generic++;
        }
        return generic * 10 >= roots.Count * 8;
    }

    private void CloseCurrentDocument()
    {
        if (_document is null) return;

        _openRequestId++;
        _layoutEpoch++;
        _pagedEpoch++;
        _thumbEpoch++;
        _tileEpoch++;
        _interactiveEpoch++;
        _searchEpoch++;
        _annotListEpoch++;
        _renderQueue.Clear();
        _thumbQueue.Clear();
        _inflight.Clear();
        _thumbInflight.Clear();
        _interactiveLoading.Clear();
        _interactiveCacheOrder.Clear();
        _failedPages.Clear();
        _wheelRemainder = 0;
        _backStack.Clear();
        _forwardStack.Clear();
        _searchMatches.Clear();
        _searchRectsByPage.Clear();
        _allAnnotations.Clear();
        ResetAnnotationHistory();
        SetAnnotationToolMode(AnnotationToolMode.None);
        _selectedRanges.Clear();
        _selectionAnchor = (-1, -1);
        _selectionFocus = (-1, -1);
        _isPointerPressedOnPage = false;
        _isDraggingSelection = false;
        _capturedSurface = null;

        PdfiumDocument old = _document;
        _document = null;
        old.Dispose();

        _zoomMode = PageZoomMode.Fit;
        _zoomFactor = 1.0;
        _layoutZoomMode = PageZoomMode.Fit;
        _layoutZoomFactor = -1;
        _isOpticalPinchActive = false;
        _isCommittingOpticalZoom = false;
        _pinchBaseZoomScale = 1.0;
        _pagedLayoutLeftWidth = _pagedLayoutLeftHeight = _pagedLayoutRightWidth = _pagedLayoutRightHeight = 0;
        ResetOpticalZoomIfNeeded();
        SetBusy(false);
        ErrorBar.IsOpen = false;
        ResetToEmptyDocumentUi();
        FocusReaderStage();
    }

    private void ResetToEmptyDocumentUi()
    {
        ClearAllContinuousPageSources();
        ClearAllThumbnailSources();
        Repeater.ItemsSource = null;
        SpreadRepeater.ItemsSource = null;
        ThumbnailRepeater.ItemsSource = null;
        _pages.Clear();
        _spreadRows.Clear();
        _thumbnails.Clear();
        _pageTops.Clear();
        _pageBottoms.Clear();
        _thumbTops.Clear();
        _thumbBottoms.Clear();
        _continuousLayoutValid = false;
        _zoomMode = PageZoomMode.Fit;
        _zoomFactor = 1.0;
        _layoutZoomMode = PageZoomMode.Fit;
        _layoutZoomFactor = -1;
        _outlineNodeCount = 0;
        _outlineSource = PdfOutlineSource.None;
        _currentPage = 0;
        _selectedThumbPage = -1;
        _activeSearchMatchIndex = -1;
        LeftPageSurface.DataContext = null;
        RightPageSurface.DataContext = null;
        AnnotationsList.ItemsSource = null;
        ResetAnnotationHistory();
        ResetSearchStateUi();
        ShowNoDocumentState();
        UpdateZoomChrome();
        UpdateEditAndSearchMenuChrome();
        UpdateAnnotationMenuChrome();
        TabMetadataChanged?.Invoke(this);
    }

    private void ShowNoDocumentState()
    {
        EmptyState.Visibility = Visibility.Visible;
        PagedHost.Visibility = Visibility.Collapsed;
        ContinuousScroller.Visibility = Visibility.Collapsed;
        OutlineTree.Visibility = Visibility.Collapsed;
        OutlineEmptyPanel.Visibility = Visibility.Visible;
        ThumbnailRepeater.Visibility = Visibility.Collapsed;
        ThumbnailEmptyPanel.Visibility = Visibility.Visible;
        AnnotationsList.Visibility = Visibility.Collapsed;
        AnnotationsEmptyPanel.Visibility = Visibility.Visible;
        AnnotationsEmptyText.Text = "未打开文档";
        OutlineCountText.Text = string.Empty;
        OutlineTree.RootNodes.Clear();
        UpdatePageChrome();
        UpdateSidebarChrome();
        RefreshInspectorStaticDocumentFields();
    }

    private void SetBusy(bool busy, string text = "正在打开文档…")
    {
        if (busy)
            BusyText.Text = text;
        BusyProgressRing.IsActive = busy;
        BusyOverlay.IsHitTestVisible = busy;
        if (!AreAnimationsEnabled)
            BusyOverlay.OpacityTransition = null;
        else if (BusyOverlay.OpacityTransition is null)
            BusyOverlay.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };
        BusyOverlay.Opacity = busy ? 1.0 : 0.0;
    }

    private void ShowError(string title, string message)
    {
        ErrorBar.Title = title;
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }

    // ---------------------------------------------------------------------
    // Outline
    // ---------------------------------------------------------------------

    private void BuildOutline(IReadOnlyList<PdfOutlineNode> roots, int totalCount, PdfOutlineSource source)
    {
        _outlineNodeCount = totalCount;
        _outlineSource = source;
        OutlineTree.ItemTemplate = (DataTemplate)Resources["OutlineItemTemplate"];
        OutlineTree.RootNodes.Clear();
        bool firstRootHandled = false;

        foreach (PdfOutlineNode item in roots)
        {
            TreeViewNode node = CreateOutlineTreeNode(item);
            if (!firstRootHandled)
            {
                firstRootHandled = true;
                if (item.Children.Count > 0 && item.Children.Count <= 200)
                {
                    node.HasUnrealizedChildren = false;
                    foreach (PdfOutlineNode child in item.Children)
                        node.Children.Add(CreateOutlineTreeNode(child));
                    node.IsExpanded = true;
                }
            }
            OutlineTree.RootNodes.Add(node);
        }

        OutlineTree.Visibility = totalCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        OutlineEmptyPanel.Visibility = totalCount > 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateSidebarChrome();
    }

    private static TreeViewNode CreateOutlineTreeNode(PdfOutlineNode item) => new()
    {
        Content = item,
        HasUnrealizedChildren = item.Children.Count > 0
    };

    private void OutlineTree_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        TreeViewNode node = args.Node;
        if (!node.HasUnrealizedChildren) return;
        node.HasUnrealizedChildren = false;
        if (node.Content is not PdfOutlineNode outline || outline.Children.Count == 0 || node.Children.Count > 0)
            return;
        foreach (PdfOutlineNode child in outline.Children)
            node.Children.Add(CreateOutlineTreeNode(child));
        SyncSidebarSelectionToCurrentPage(scrollIntoView: false);
    }

    private async void OutlineTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (_suppressOutlineSelectionNav) return;
        try
        {
            PdfOutlineNode? node = ResolveOutlineNode(args.InvokedItem);
            if (node is not null && node.PageIndex >= 0 && _document is not null)
            {
                double ratio = ComputeOutlineTargetRatio(node, _document);
                await NavigateWithHistoryAsync(node.PageIndex, ratio, animate: false);
                DismissSidebarIfOverlay();
            }
        }
        catch (Exception ex)
        {
            ShowError("无法打开目录项", ex.Message);
        }
    }

    // ---------------------------------------------------------------------
    // Sidebar tabs & virtualized thumbnails
    // ---------------------------------------------------------------------

    private void UpdateSidebarChrome()
    {
        bool isOutline = _sidebarTab == SidebarTab.Outline;
        bool isThumb = _sidebarTab == SidebarTab.Thumbnails;
        bool isAnnots = _sidebarTab == SidebarTab.Annotations;
        bool isSearch = _sidebarTab == SidebarTab.Search;

        MsMenuViewSidebar.IsChecked = _showSidebar;
        MsMenuViewOutline.IsChecked = _showSidebar && isOutline;
        MsMenuViewThumbnails.IsChecked = _showSidebar && isThumb;
        MsMenuViewAnnotationsSidebar.IsChecked = _showSidebar && isAnnots;
        MsMenuViewSearchSidebar.IsChecked = _showSidebar && isSearch;

        AppleMenuViewToggleSidebar.Text = _showSidebar ? "隐藏边栏" : "显示边栏";
        AppleMenuViewOutline.IsChecked = _showSidebar && isOutline;
        AppleMenuViewThumbnails.IsChecked = _showSidebar && isThumb;
        AppleMenuViewAnnotationsSidebar.IsChecked = _showSidebar && isAnnots;

        bool isApple = _menuBarStandard == MenuBarStandard.Apple;
        string navTitle = isApple ? "边栏" : "导航";
        string navPaneName = isApple ? "边栏" : "导航窗格";
        TopNavigationButton.IsChecked = _showSidebar;
        ToolTipService.SetToolTip(TopNavigationButton, $"{navPaneName} (Ctrl+Alt+1)");
        AutomationProperties.SetName(TopNavigationButton, navPaneName);
        if (SidebarHeaderTitleText is not null)
            SidebarHeaderTitleText.Text = navTitle;
        if (SidebarCloseButton is not null)
        {
            AutomationProperties.SetName(SidebarCloseButton, $"关闭{navPaneName}");
            ToolTipService.SetToolTip(SidebarCloseButton, $"关闭{navPaneName} (Ctrl+Alt+1)");
        }

        if (SidebarSelectorBar is not null)
        {
            SelectorBarItem targetItem = _sidebarTab switch
            {
                SidebarTab.Thumbnails => SidebarTabThumbnailsItem,
                SidebarTab.Annotations => SidebarTabAnnotationsItem,
                SidebarTab.Search => SidebarTabSearchItem,
                _ => SidebarTabOutlineItem
            };
            if (!ReferenceEquals(SidebarSelectorBar.SelectedItem, targetItem))
            {
                _suppressSidebarSelectorSync = true;
                try
                {
                    SidebarSelectorBar.SelectedItem = targetItem;
                }
                finally
                {
                    _suppressSidebarSelectorSync = false;
                }
            }
        }

        OutlinePanel.Visibility = isOutline ? Visibility.Visible : Visibility.Collapsed;
        ThumbnailPanel.Visibility = isThumb ? Visibility.Visible : Visibility.Collapsed;
        AnnotationsPanel.Visibility = isAnnots ? Visibility.Visible : Visibility.Collapsed;
        SearchResultsPanel.Visibility = isSearch ? Visibility.Visible : Visibility.Collapsed;
        UpdateSplitViewAndStageChrome();
        UpdateEditAndSearchMenuChrome();

        if (_document is null)
        {
            OutlineCountText.Text = string.Empty;
        }
        else if (isSearch)
        {
            OutlineCountText.Text = _searchMatches.Count > 0
                ? $"{FormatSearchMatchTotal(_searchMatches.Count)} 处"
                : string.Empty;
        }
        else if (isOutline)
        {
            OutlineCountText.Text = _outlineNodeCount > 0
                ? (_outlineSource is not PdfOutlineSource.None and not PdfOutlineSource.Bookmarks
                    ? $"{_outlineNodeCount} 项 · 自动识别"
                    : $"{_outlineNodeCount} 项")
                : string.Empty;
        }
        else if (isThumb)
        {
            OutlineCountText.Text = $"{_document.PageCount} 页";
        }
        else
        {
            OutlineCountText.Text = _allAnnotations.Count > 0 ? $"{_allAnnotations.Count} 条" : string.Empty;
        }

        OutlineCountText.Visibility = string.IsNullOrEmpty(OutlineCountText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void SetSidebarTab(SidebarTab tab, bool fromUser)
    {
        SidebarTab previousTab = _sidebarTab;
        if (fromUser)
            _userChoseSidebarTab = true;

        _sidebarTab = tab;
        UpdateSidebarChrome();

        if (_isInitialized &&
            _showSidebar &&
            previousTab != tab &&
            Environment.TickCount64 - _lastSidebarOpenAnimTick > 120)
        {
            UIElement activePanel = tab switch
            {
                SidebarTab.Thumbnails => ThumbnailPanel,
                SidebarTab.Annotations => AnnotationsPanel,
                SidebarTab.Search => SearchResultsPanel,
                _ => OutlinePanel
            };
            PlayEntranceMicroAnimation(activePanel, 0f, 8f, startOpacity: 0.18, durationMs: 165);
        }

        if (_document is not null && _sidebarTab == SidebarTab.Thumbnails)
        {
            RefreshThumbnailWindow();
            SyncSidebarSelectionToCurrentPage(scrollIntoView: true);
        }
        else if (_document is not null && _sidebarTab == SidebarTab.Outline)
        {
            SyncSidebarSelectionToCurrentPage(scrollIntoView: false);
        }
        else if (_sidebarTab == SidebarTab.Annotations)
        {
            UpdateAnnotationsSidebarListUi();
        }
        else if (_sidebarTab == SidebarTab.Search)
        {
            UpdateSearchSidebarEmptyState();
            if (fromUser)
                FocusSidebarSearchBoxReliable();
        }
    }

    private void ActivateOrToggleSidebarTab(SidebarTab tab)
    {
        if (!_showSidebar)
        {
            SetSidebarVisible(true);
            SetSidebarTab(tab, fromUser: true);
        }
        else if (_sidebarTab == tab)
        {
            SetSidebarVisible(false);
        }
        else
        {
            SetSidebarTab(tab, fromUser: true);
        }
    }

    private void BuildThumbnails(PdfiumDocument document)
    {
        ClearAllThumbnailSources();
        ThumbnailRepeater.ItemsSource = null;
        _thumbnails.Clear();
        _thumbnails.Capacity = Math.Max(_thumbnails.Capacity, document.PageCount);
        _thumbTops.Clear();
        _thumbBottoms.Clear();

        double y = 4;
        foreach (PdfPageInfo info in document.Pages)
        {
            (double w, double h) = FitPageToBox(info, 196, 196);
            (int pxW, int pxH) = ComputeThumbnailPixels(w, h, _rasterScale);
            _thumbnails.Add(new PdfThumbnailVm(info.Index, w, h, pxW, pxH));

            double itemHeight = h + 28;
            _thumbTops.Add(y);
            _thumbBottoms.Add(y + itemHeight);
            y += itemHeight + 8;
        }

        bool hasPages = _thumbnails.Count > 0;
        ThumbnailRepeater.ItemsSource = _thumbnails.ToArray();
        ThumbnailRepeater.Visibility = hasPages ? Visibility.Visible : Visibility.Collapsed;
        ThumbnailEmptyPanel.Visibility = hasPages ? Visibility.Collapsed : Visibility.Visible;
        _selectedThumbPage = -1;
    }

    private static (int Width, int Height) ComputeThumbnailPixels(double dipWidth, double dipHeight, double rasterScale)
    {
        double scale = Math.Clamp(rasterScale, 1.0, 2.0);
        double w = dipWidth * scale;
        double h = dipHeight * scale;
        const double maxDim = 360;
        double shrink = Math.Min(1.0, Math.Min(maxDim / Math.Max(1, w), maxDim / Math.Max(1, h)));
        return (Math.Max(1, (int)Math.Round(w * shrink)), Math.Max(1, (int)Math.Round(h * shrink)));
    }

    private async void ThumbnailItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: int pageIndex } && _document is not null)
            {
                await NavigateWithHistoryAsync(pageIndex, 0.0, animate: false);
                DismissSidebarIfOverlay();
            }
        }
        catch (Exception ex)
        {
            ShowError("无法跳转页面", ex.Message);
        }
    }

    private void ThumbnailScroller_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        RefreshThumbnailWindow();
    }

    private void RefreshThumbnailWindow()
    {
        if (_document is null || _thumbnails.Count == 0 || !_showSidebar || _sidebarTab != SidebarTab.Thumbnails)
            return;

        double top = ThumbnailScroller.VerticalOffset;
        double viewportH = ThumbnailScroller.ViewportHeight > 1 ? ThumbnailScroller.ViewportHeight : Math.Max(300, ActualHeight - 100);
        double bottom = top + viewportH;

        int lo = 0, hi = _thumbBottoms.Count - 1, startIdx = hi;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_thumbBottoms[mid] > top)
            {
                startIdx = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        int first = Math.Clamp(startIdx, 0, _thumbnails.Count - 1);
        int last = first;
        for (int i = first; i < _thumbnails.Count; i++)
        {
            if (_thumbTops[i] >= bottom) break;
            last = i;
        }

        _thumbVisibleStart = Math.Max(0, first - 3);
        _thumbVisibleEnd = Math.Min(_thumbnails.Count - 1, last + 6);

        _thumbQueue.Clear();
        for (int i = _thumbVisibleStart; i <= _thumbVisibleEnd; i++)
        {
            if (_thumbnails[i].Source is not null || _thumbInflight.Contains(i))
                continue;
            _thumbQueue.Add(i);
        }

        double center = top + viewportH * 0.5;
        _thumbQueue.Sort((a, b) =>
        {
            double ca = (_thumbTops[a] + _thumbBottoms[a]) * 0.5;
            double cb = (_thumbTops[b] + _thumbBottoms[b]) * 0.5;
            double sa = Math.Abs(ca - center) + (a < first || a > last ? 2000 : 0);
            double sb = Math.Abs(cb - center) + (b < first || b > last ? 2000 : 0);
            return sa.CompareTo(sb);
        });

        if (!_thumbPumpRunning && _thumbQueue.Count > 0)
            _ = PumpThumbnailQueueAsync();
        TrimReadyThumbnails();
    }

    private async Task PumpThumbnailQueueAsync()
    {
        if (_thumbPumpRunning) return;
        _thumbPumpRunning = true;
        try
        {
            while (_document is not null && _showSidebar && _sidebarTab == SidebarTab.Thumbnails && _thumbQueue.Count > 0)
            {
                int index = _thumbQueue[0];
                _thumbQueue.RemoveAt(0);
                if (index < 0 || index >= _thumbnails.Count) continue;

                PdfThumbnailVm item = _thumbnails[index];
                if (item.Source is not null || _thumbInflight.Contains(index)) continue;

                _thumbInflight.Add(index);
                int epoch = _thumbEpoch;
                PdfiumDocument document = _document;
                bool invert = _invertPageColors;
                bool showAnnots = _showAnnotationsOnPage;
                int pxW = item.PixelWidth;
                int pxH = item.PixelHeight;
                PooledPageBitmap? rendered = null;
                try
                {
                    rendered = await Task.Run(() =>
                    {
                        if (IsStaleThumbWorker(epoch, document, index))
                            return null;
                        return document.TryRenderPagePooled(
                            index, pxW, pxH, invert,
                            () => IsStaleThumbWorker(epoch, document, index),
                            showAnnotations: showAnnots);
                    });

                    if (rendered is null || epoch != _thumbEpoch || !ReferenceEquals(document, _document) ||
                        index < _thumbVisibleStart || index > _thumbVisibleEnd)
                        continue;

                    _thumbnails[index].Source = BitmapFactory.CreateWriteableBitmap(rendered);
                    _readyThumbIndices.Add(index);
                    TrimReadyThumbnails();
                }
                catch
                {
                    // Non-fatal for thumbnails; main reader rendering reports errors.
                }
                finally
                {
                    rendered?.Dispose();
                    _thumbInflight.Remove(index);
                }
            }
        }
        finally
        {
            _thumbPumpRunning = false;
            if (_document is not null && _showSidebar && _sidebarTab == SidebarTab.Thumbnails && _thumbQueue.Count > 0)
                _ = PumpThumbnailQueueAsync();
        }
    }

    private bool IsStaleThumbWorker(int epoch, PdfiumDocument document, int index)
        => epoch != Volatile.Read(ref _thumbEpoch)
           || !ReferenceEquals(document, Volatile.Read(ref _document))
           || !_showSidebar
           || _sidebarTab != SidebarTab.Thumbnails
           || index < Volatile.Read(ref _thumbVisibleStart)
           || index > Volatile.Read(ref _thumbVisibleEnd);

    private void ClearAllThumbnailSources()
    {
        if (_readyThumbIndices.Count == 0) return;
        foreach (int idx in _readyThumbIndices.ToArray())
        {
            if (idx >= 0 && idx < _thumbnails.Count)
                _thumbnails[idx].Source = null;
        }
        _readyThumbIndices.Clear();
    }

    private void TrimReadyThumbnails()
    {
        while (_readyThumbIndices.Count > MaxReadyThumbnails)
        {
            int victim = -1;
            int bestDist = -1;
            foreach (int idx in _readyThumbIndices)
            {
                if (idx >= _thumbVisibleStart && idx <= _thumbVisibleEnd) continue;
                int dist = Math.Abs(idx - _currentPage);
                if (dist > bestDist)
                {
                    bestDist = dist;
                    victim = idx;
                }
            }
            if (victim < 0) return;
            _readyThumbIndices.Remove(victim);
            if (victim >= 0 && victim < _thumbnails.Count)
                _thumbnails[victim].Source = null;
        }
    }

    private void SyncSidebarSelectionToCurrentPage(bool scrollIntoView)
    {
        if (_document is null || _thumbnails.Count == 0) return;
        int page = Math.Clamp(_currentPage, 0, _thumbnails.Count - 1);

        if (_selectedThumbPage != page)
        {
            if (_selectedThumbPage >= 0 && _selectedThumbPage < _thumbnails.Count)
                _thumbnails[_selectedThumbPage].IsSelected = false;
            _thumbnails[page].IsSelected = true;
            _selectedThumbPage = page;
        }

        if (scrollIntoView && _showSidebar && _sidebarTab == SidebarTab.Thumbnails && !_isPointerOverSidebar &&
            page < _thumbTops.Count && ThumbnailScroller.ViewportHeight > 10)
        {
            double itemTop = _thumbTops[page];
            double itemBottom = _thumbBottoms[page];
            double viewTop = ThumbnailScroller.VerticalOffset;
            double viewBottom = viewTop + ThumbnailScroller.ViewportHeight;
            if (itemTop < viewTop || itemBottom > viewBottom)
            {
                double centered = Math.Clamp(itemTop - ThumbnailScroller.ViewportHeight * 0.3, 0, ThumbnailScroller.ScrollableHeight);
                ThumbnailScroller.ChangeView(null, centered, null, disableAnimation: true);
            }
        }

        if (_outlineNodeCount > 0 && OutlineTree.RootNodes.Count > 0)
        {
            TreeViewNode? match = FindActiveOutlineTreeNode(OutlineTree.RootNodes, page);
            if (!ReferenceEquals(OutlineTree.SelectedNode, match))
            {
                _suppressOutlineSelectionNav = true;
                try { OutlineTree.SelectedNode = match; }
                finally { _suppressOutlineSelectionNav = false; }
            }
        }
    }

    private static TreeViewNode? FindActiveOutlineTreeNode(IList<TreeViewNode> nodes, int targetPage)
    {
        TreeViewNode? best = null;
        foreach (TreeViewNode node in nodes)
        {
            if (node.Content is PdfOutlineNode item && item.PageIndex >= 0 && item.PageIndex <= targetPage)
                best = node;

            if (node.IsExpanded && node.Children.Count > 0)
            {
                TreeViewNode? childMatch = FindActiveOutlineTreeNode(node.Children, targetPage);
                if (childMatch is not null)
                    best = childMatch;
            }
        }
        return best;
    }

    private static PdfOutlineNode? ResolveOutlineNode(object? invokedItem)
    {
        if (invokedItem is PdfOutlineNode outline)
            return outline;
        if (invokedItem is TreeViewNode node)
            return node.Content as PdfOutlineNode;
        return null;
    }

    private static double ComputeOutlineTargetRatio(PdfOutlineNode node, PdfiumDocument document)
    {
        if (node.Top is not float top || node.PageIndex < 0 || node.PageIndex >= document.PageCount)
            return 0.0;

        float height = document.Pages[node.PageIndex].HeightPoints;
        if (height <= 0f || !float.IsFinite(top))
            return 0.0;

        double raw = (height - top) / height;
        return Math.Clamp(raw - 0.015, 0.0, 0.92);
    }

    // ---------------------------------------------------------------------
    // View modes, page navigation
    // ---------------------------------------------------------------------

    private static ViewMode? ParseMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        "single" or "page" => ViewMode.Single,
        "double" or "spread" or "two" => ViewMode.Double,
        "double-continuous" or "doublecontinuous" or "two-continuous" => ViewMode.DoubleContinuous,
        "continuous" or "scroll" => ViewMode.Continuous,
        _ => null
    };

    private static ReaderThemePreference ParseTheme(string? theme) => theme?.ToLowerInvariant() switch
    {
        "light" => ReaderThemePreference.Light,
        "dark" => ReaderThemePreference.Dark,
        _ => ReaderThemePreference.System
    };

    private void UpdateModeButtons()
    {
        bool isContinuous = _viewMode == ViewMode.Continuous;
        bool isDoubleContinuous = _viewMode == ViewMode.DoubleContinuous;
        bool isSingle = _viewMode == ViewMode.Single;
        bool isDouble = _viewMode == ViewMode.Double;
        bool canCoverAlone = _viewMode is ViewMode.Double or ViewMode.DoubleContinuous;

        MsMenuViewContinuous.IsChecked = isContinuous;
        MsMenuViewDoubleContinuous.IsChecked = isDoubleContinuous;
        MsMenuViewSingle.IsChecked = isSingle;
        MsMenuViewDouble.IsChecked = isDouble;
        MsMenuViewCoverAlone.IsEnabled = canCoverAlone;
        MsMenuViewCoverAlone.IsChecked = _coverPageAlone;

        AppleMenuViewContinuous.IsChecked = isContinuous;
        AppleMenuViewDoubleContinuous.IsChecked = isDoubleContinuous;
        AppleMenuViewSingle.IsChecked = isSingle;
        AppleMenuViewDouble.IsChecked = isDouble;
        AppleMenuViewCoverAlone.IsEnabled = canCoverAlone;
        AppleMenuViewCoverAlone.IsChecked = _coverPageAlone;
    }

    private static (int Left, int Right) GetSpreadPairForPage(int pageIndex, int count, bool coverPageAlone)
    {
        if (count <= 0) return (0, -1);
        pageIndex = Math.Clamp(pageIndex, 0, count - 1);

        int left;
        if (coverPageAlone)
        {
            if (pageIndex == 0)
                return (0, -1);
            left = pageIndex % 2 == 1 ? pageIndex : pageIndex - 1;
        }
        else
        {
            left = pageIndex - (pageIndex % 2);
        }

        int right = left + 1 < count ? left + 1 : -1;
        return (left, right);
    }

    private static int GetNextSpreadTarget(int pageIndex, int count, int direction, bool coverPageAlone)
    {
        if (count <= 0) return -1;
        (int left, int right) = GetSpreadPairForPage(pageIndex, count, coverPageAlone);
        if (direction > 0)
        {
            int next = right >= 0 ? right + 1 : left + 1;
            return next < count ? next : -1;
        }
        if (direction < 0)
        {
            if (left <= 0) return -1;
            (int prevLeft, _) = GetSpreadPairForPage(left - 1, count, coverPageAlone);
            return prevLeft;
        }
        return left;
    }

    private async void ModeToggle_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not ToggleButton { Tag: string tag } || ParseMode(tag) is not ViewMode mode)
                return;

            if (_document is null)
            {
                _viewMode = mode;
                UpdateModeButtons();
                return;
            }

            if (mode == _viewMode)
            {
                UpdateModeButtons();
                return;
            }

            await SwitchViewModeAsync(mode);
        }
        catch (Exception ex)
        {
            ShowError("无法切换视图", ex.Message);
            UpdateModeButtons();
        }
    }

    private async Task SwitchViewModeAsync(ViewMode mode)
    {
        if (_document is null) return;

        ResetOpticalZoomIfNeeded();
        bool wasContinuous = IsContinuousActive;
        (int page, double ratio) anchor = wasContinuous ? CaptureAnchor() : (Math.Clamp(_currentPage, 0, _document.PageCount - 1), 0.0);

        _currentPage = anchor.page;
        _viewMode = mode;
        UpdateModeButtons();

        if (IsContinuousMode(mode))
        {
            PagedHost.Visibility = Visibility.Collapsed;
            ContinuousScroller.Visibility = Visibility.Visible;
            LeftPageSurface.DataContext = null;
            RightPageSurface.DataContext = null;
            ApplyContinuousLayout(force: true, clearExistingSources: false, deferRasterization: false);
            UpdatePageChrome();
            UpdateZoomChrome();
            await RestoreAnchorAsync(anchor.page, anchor.ratio, animate: false);
            SyncScrollerOpticalZoomLimits();
            PlayEntranceMicroAnimation(ContinuousScroller, 0f, 6f, startOpacity: 0.35, durationMs: 165);
        }
        else
        {
            _layoutEpoch++;
            _tileEpoch++;
            _renderQueue.Clear();
            _inflight.Clear();
            _failedPages.Clear();
            ContinuousScroller.Visibility = Visibility.Collapsed;
            PagedHost.Visibility = Visibility.Visible;
            ClearAllContinuousPageSources();
            await RenderPagedAsync(clearExistingSources: true, resetScroll: true);
            SyncScrollerOpticalZoomLimits();
            PlayEntranceMicroAnimation(PagedHost, 0f, 6f, startOpacity: 0.35, durationMs: 165);
        }
    }

    private async void PrevButton_Click(object sender, RoutedEventArgs e)
    {
        try { await StepPageAsync(-1); }
        catch (Exception ex) { ShowError("无法翻页", ex.Message); }
    }

    private async void NextButton_Click(object sender, RoutedEventArgs e)
    {
        try { await StepPageAsync(1); }
        catch (Exception ex) { ShowError("无法翻页", ex.Message); }
    }

    private async void PagedPrevButton_Click(object sender, RoutedEventArgs e)
    {
        try { await StepPageAsync(-1); }
        catch (Exception ex) { ShowError("无法翻页", ex.Message); }
    }

    private async void PagedNextButton_Click(object sender, RoutedEventArgs e)
    {
        try { await StepPageAsync(1); }
        catch (Exception ex) { ShowError("无法翻页", ex.Message); }
    }

    private async Task StepPageAsync(int direction)
    {
        if (_document is null) return;
        int count = _document.PageCount;
        int target;

        if (_viewMode == ViewMode.Continuous)
        {
            target = Math.Clamp(_currentPage + direction, 0, count - 1);
            if (target == _currentPage) return;
            await NavigateToPageAsync(target, animate: false);
        }
        else if (_viewMode == ViewMode.Single)
        {
            target = _currentPage + direction;
            if (target < 0 || target >= count) return;
            await NavigateToPageAsync(target, animate: false);
        }
        else
        {
            target = GetNextSpreadTarget(_currentPage, count, direction, _coverPageAlone);
            if (target < 0 || target >= count) return;
            await NavigateToPageAsync(target, animate: false);
        }
    }

    private bool CanStepPaged(int direction)
    {
        if (_document is null) return false;
        int count = _document.PageCount;
        if (_viewMode == ViewMode.Single)
        {
            int target = _currentPage + direction;
            return target >= 0 && target < count;
        }
        if (_viewMode is ViewMode.Double or ViewMode.DoubleContinuous)
            return GetNextSpreadTarget(_currentPage, count, direction, _coverPageAlone) >= 0;
        return true;
    }

    private Task NavigateToPageAsync(int pageIndex, bool animate)
        => NavigateToLocationAsync(pageIndex, 0.0, animate);

    private async Task NavigateToLocationAsync(int pageIndex, double ratioInPage, bool animate)
    {
        if (_document is null) return;

        pageIndex = Math.Clamp(pageIndex, 0, _document.PageCount - 1);
        int previousPage = _currentPage;
        if (IsContinuousActive)
        {
            _currentPage = pageIndex;
            await RestoreAnchorAsync(pageIndex, ratioInPage, animate);
        }
        else
        {
            _currentPage = pageIndex;
            await RenderPagedAsync();
            if (pageIndex != previousPage)
            {
                float dirOffset = pageIndex > previousPage ? 14f : -14f;
                PlayEntranceMicroAnimation(SpreadHost, dirOffset, 0f, startOpacity: 0.58, durationMs: 150);
            }
        }
        SyncSidebarSelectionToCurrentPage(scrollIntoView: true);
    }

    private async void PagePagerPrevButton_Click(object sender, RoutedEventArgs e)
    {
        try { await StepPageAsync(-1); }
        catch (Exception ex) { ShowError("无法翻页", ex.Message); }
    }

    private async void PagePagerNextButton_Click(object sender, RoutedEventArgs e)
    {
        try { await StepPageAsync(+1); }
        catch (Exception ex) { ShowError("无法翻页", ex.Message); }
    }

    private async void PagePagerNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressPagerSelectionChanged || _isDisposed || _document is null)
            return;

        int count = _document.PageCount;
        if (count <= 0)
            return;

        if (double.IsNaN(args.NewValue))
        {
            SyncPagerControlToCurrentPage();
            return;
        }

        int targetPage = Math.Clamp((int)Math.Round(args.NewValue) - 1, 0, count - 1);
        if (targetPage == _currentPage)
        {
            SyncPagerControlToCurrentPage();
            return;
        }

        try
        {
            ErrorBar.IsOpen = false;
            await NavigateWithHistoryAsync(targetPage, 0.0, animate: false);
            SyncPagerControlToCurrentPage();
        }
        catch (Exception ex)
        {
            ShowError("无法跳转", ex.Message);
            SyncPagerControlToCurrentPage();
        }
    }

    private void PagePager_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && IsPagerInputBoxFocused())
        {
            FocusReaderStage();
        }
    }

    private void SyncPagerControlEmptyState()
    {
        _suppressPagerSelectionChanged = true;
        try
        {
            PagePagerNumberBox.IsEnabled = false;
            PagePagerPrevButton.IsEnabled = false;
            PagePagerNextButton.IsEnabled = false;
            PagePagerNumberBox.Maximum = 1;
            PagePagerNumberBox.Value = 1;
            PagePagerTotalText.Text = "/ 1";
        }
        finally
        {
            _suppressPagerSelectionChanged = false;
        }
    }

    private void SyncPagerControlToCurrentPage(bool onlyWhenInputUnfocused = false)
    {
        if (_document is null)
        {
            SyncPagerControlEmptyState();
            return;
        }

        int count = Math.Max(1, _document.PageCount);
        int targetIndex = Math.Clamp(_currentPage, 0, count - 1);
        bool canPrevious = _viewMode == ViewMode.Continuous ? _currentPage > 0 : CanStepPaged(-1);
        bool canNext = _viewMode == ViewMode.Continuous ? _currentPage < count - 1 : CanStepPaged(1);

        _suppressPagerSelectionChanged = true;
        try
        {
            PagePagerNumberBox.IsEnabled = true;
            PagePagerNumberBox.Maximum = count;
            PagePagerTotalText.Text = $"/ {count}";
            PagePagerPrevButton.IsEnabled = canPrevious;
            PagePagerNextButton.IsEnabled = canNext;
            if ((!onlyWhenInputUnfocused || !IsPagerInputBoxFocused()) &&
                PagePagerNumberBox.Value != targetIndex + 1)
            {
                PagePagerNumberBox.Value = targetIndex + 1;
            }
        }
        finally
        {
            _suppressPagerSelectionChanged = false;
        }
    }

    private NavHistoryEntry CaptureCurrentNavEntry()
    {
        if (_document is null) return default;
        if (IsContinuousActive)
        {
            (int page, double ratio) anchor = CaptureAnchor();
            return new NavHistoryEntry(anchor.page, anchor.ratio);
        }
        return new NavHistoryEntry(Math.Clamp(_currentPage, 0, _document.PageCount - 1), 0.0);
    }

    private async Task NavigateWithHistoryAsync(int pageIndex, double ratioInPage, bool animate)
    {
        if (_document is null) return;
        pageIndex = Math.Clamp(pageIndex, 0, _document.PageCount - 1);
        ratioInPage = Math.Clamp(ratioInPage, 0.0, 0.98);

        NavHistoryEntry current = CaptureCurrentNavEntry();
        if (current.PageIndex != pageIndex || Math.Abs(current.Ratio - ratioInPage) > 0.05)
        {
            if (_backStack.Count == 0 ||
                _backStack[^1].PageIndex != current.PageIndex ||
                Math.Abs(_backStack[^1].Ratio - current.Ratio) > 0.03)
            {
                _backStack.Add(current);
                if (_backStack.Count > MaxHistoryEntries)
                    _backStack.RemoveAt(0);
            }
            _forwardStack.Clear();
        }

        await NavigateToLocationAsync(pageIndex, ratioInPage, animate);
        UpdatePageChrome();
    }

    private async Task GoBackAsync()
    {
        if (_document is null || _backStack.Count == 0) return;
        NavHistoryEntry current = CaptureCurrentNavEntry();
        NavHistoryEntry target = _backStack[^1];
        _backStack.RemoveAt(_backStack.Count - 1);

        _forwardStack.Add(current);
        if (_forwardStack.Count > MaxHistoryEntries)
            _forwardStack.RemoveAt(0);

        await NavigateToLocationAsync(target.PageIndex, target.Ratio, animate: false);
        UpdatePageChrome();
    }

    private async Task GoForwardAsync()
    {
        if (_document is null || _forwardStack.Count == 0) return;
        NavHistoryEntry current = CaptureCurrentNavEntry();
        NavHistoryEntry target = _forwardStack[^1];
        _forwardStack.RemoveAt(_forwardStack.Count - 1);

        _backStack.Add(current);
        if (_backStack.Count > MaxHistoryEntries)
            _backStack.RemoveAt(0);

        await NavigateToLocationAsync(target.PageIndex, target.Ratio, animate: false);
        UpdatePageChrome();
    }

    private async void HistoryBackButton_Click(object sender, RoutedEventArgs e)
    {
        try { await GoBackAsync(); }
        catch (Exception ex) { ShowError("无法后退", ex.Message); }
    }

    private async void HistoryForwardButton_Click(object sender, RoutedEventArgs e)
    {
        try { await GoForwardAsync(); }
        catch (Exception ex) { ShowError("无法前进", ex.Message); }
    }

    private void UpdateEditAndSearchMenuChrome()
    {
        bool hasDoc = _document is not null;
        bool hasSelection = hasDoc && _selectedRanges.Count > 0;
        bool hasMatches = hasDoc && _searchMatches.Count > 0;

        MsMenuEditCopy.IsEnabled = hasSelection;
        MsMenuEditSelectAll.IsEnabled = hasDoc;
        MsMenuEditClearSelection.IsEnabled = hasSelection;
        MsMenuEditFind.IsEnabled = hasDoc;
        MsMenuEditFindNext.IsEnabled = hasMatches;
        MsMenuEditFindPrev.IsEnabled = hasMatches;
        MsMenuEditUseSelectionForFind.IsEnabled = hasSelection;
        MsMenuFileSave.IsEnabled = hasDoc;
        MsMenuFileSaveAs.IsEnabled = hasDoc;

        AppleMenuEditCopy.IsEnabled = hasSelection;
        AppleMenuEditSelectAll.IsEnabled = hasDoc;
        AppleMenuEditClearSelection.IsEnabled = hasSelection;
        AppleMenuEditFind.IsEnabled = hasDoc;
        AppleMenuEditFindNext.IsEnabled = hasMatches;
        AppleMenuEditFindPrev.IsEnabled = hasMatches;
        AppleMenuEditUseSelectionForFind.IsEnabled = hasSelection;
        AppleMenuFileSave.IsEnabled = hasDoc;
        AppleMenuFileSaveAs.IsEnabled = hasDoc;

        SidebarSearchBox.IsEnabled = hasDoc;
        SidebarMatchCaseToggle.IsEnabled = hasDoc;
        SidebarWholeWordToggle.IsEnabled = hasDoc;
        SidebarSearchPrevButton.IsEnabled = hasMatches;
        SidebarSearchNextButton.IsEnabled = hasMatches;

        UpdateAnnotationMenuChrome();
    }

    private void UpdatePageChrome()
    {
        if (_document is null)
        {
            SyncPagerControlEmptyState();
            PagedPrevButton.IsEnabled = false;
            PagedNextButton.IsEnabled = false;
            PagedPrevButton.Opacity = 0.32;
            PagedNextButton.Opacity = 0.32;
            PagedPrevButton.Scale = Vector3.One;
            PagedNextButton.Scale = Vector3.One;

            MsMenuFileCloseDocument.IsEnabled = false;
            MsMenuFileRevealInExplorer.IsEnabled = false;
            MsMenuFileDocInfo.IsEnabled = false;

            MsMenuGoPrevPage.IsEnabled = false;
            MsMenuGoNextPage.IsEnabled = false;
            MsMenuGoPageUp.IsEnabled = false;
            MsMenuGoPageDown.IsEnabled = false;
            MsMenuGoFirstPage.IsEnabled = false;
            MsMenuGoLastPage.IsEnabled = false;
            MsMenuGoBack.IsEnabled = false;
            MsMenuGoForward.IsEnabled = false;
            MsMenuGoToPage.IsEnabled = false;

            AppleMenuFileCloseDocument.IsEnabled = false;
            AppleMenuFileRevealInExplorer.IsEnabled = false;
            AppleMenuToolsInspector.IsEnabled = false;

            AppleMenuGoPrevPage.IsEnabled = false;
            AppleMenuGoNextPage.IsEnabled = false;
            AppleMenuGoPageUp.IsEnabled = false;
            AppleMenuGoPageDown.IsEnabled = false;
            AppleMenuGoFirstPage.IsEnabled = false;
            AppleMenuGoLastPage.IsEnabled = false;
            AppleMenuGoBack.IsEnabled = false;
            AppleMenuGoForward.IsEnabled = false;
            AppleMenuGoToPageDialog.IsEnabled = false;
            UpdateEditAndSearchMenuChrome();
            return;
        }

        int count = _document.PageCount;
        _currentPage = Math.Clamp(_currentPage, 0, count - 1);
        SyncPagerControlToCurrentPage(onlyWhenInputUnfocused: true);

        bool canPrevious = _viewMode == ViewMode.Continuous ? _currentPage > 0 : CanStepPaged(-1);
        bool canNext = _viewMode == ViewMode.Continuous ? _currentPage < count - 1 : CanStepPaged(1);
        PagedPrevButton.IsEnabled = canPrevious;
        PagedNextButton.IsEnabled = canNext;
        PagedPrevButton.Opacity = canPrevious ? 1.0 : 0.32;
        PagedNextButton.Opacity = canNext ? 1.0 : 0.32;
        if (!canPrevious) PagedPrevButton.Scale = Vector3.One;
        if (!canNext) PagedNextButton.Scale = Vector3.One;

        MsMenuFileCloseDocument.IsEnabled = true;
        MsMenuFileRevealInExplorer.IsEnabled = true;
        MsMenuFileDocInfo.IsEnabled = true;

        MsMenuGoPrevPage.IsEnabled = canPrevious;
        MsMenuGoNextPage.IsEnabled = canNext;
        MsMenuGoPageUp.IsEnabled = true;
        MsMenuGoPageDown.IsEnabled = true;
        MsMenuGoFirstPage.IsEnabled = _currentPage > 0;
        MsMenuGoLastPage.IsEnabled = _currentPage < count - 1;
        MsMenuGoBack.IsEnabled = _backStack.Count > 0;
        MsMenuGoForward.IsEnabled = _forwardStack.Count > 0;
        MsMenuGoToPage.IsEnabled = true;

        AppleMenuFileCloseDocument.IsEnabled = true;
        AppleMenuFileRevealInExplorer.IsEnabled = true;
        AppleMenuToolsInspector.IsEnabled = true;

        AppleMenuGoPrevPage.IsEnabled = canPrevious;
        AppleMenuGoNextPage.IsEnabled = canNext;
        AppleMenuGoPageUp.IsEnabled = true;
        AppleMenuGoPageDown.IsEnabled = true;
        AppleMenuGoFirstPage.IsEnabled = _currentPage > 0;
        AppleMenuGoLastPage.IsEnabled = _currentPage < count - 1;
        AppleMenuGoBack.IsEnabled = _backStack.Count > 0;
        AppleMenuGoForward.IsEnabled = _forwardStack.Count > 0;
        AppleMenuGoToPageDialog.IsEnabled = true;
        UpdateEditAndSearchMenuChrome();
        RefreshInspectorLiveContextFields();
    }

    private void ToggleSidebar() => SetSidebarVisible(!_showSidebar);

    private void SetSidebarVisible(bool visible)
    {
        if (_showSidebar == visible)
        {
            UpdateSidebarChrome();
            return;
        }

        if (visible)
        {
            _preferInspectorInCompactWidth = false;
            double compactHostWidth = ReaderSplitView.ActualWidth;
            if (compactHostWidth > 0 && compactHostWidth < DualPaneInlineMinWidth && _showInspector)
            {
                _showInspector = false;
                UpdateInspectorChrome();
            }
        }

        _showSidebar = visible;
        UpdateSidebarChrome();
        if (visible && _isInitialized && !_isDraggingSidebarResizer)
        {
            _lastSidebarOpenAnimTick = Environment.TickCount64;
            PlayEntranceMicroAnimation(SidebarContentHost, -12f, 0f, startOpacity: 0.25, durationMs: 185);
        }
        if (_document is not null)
        {
            RestartResizeTimer();
            if (visible)
            {
                if (_sidebarTab == SidebarTab.Thumbnails)
                {
                    RefreshThumbnailWindow();
                    SyncSidebarSelectionToCurrentPage(scrollIntoView: true);
                }
                else if (_sidebarTab == SidebarTab.Outline)
                {
                    SyncSidebarSelectionToCurrentPage(scrollIntoView: false);
                }
                else if (_sidebarTab == SidebarTab.Annotations)
                {
                    UpdateAnnotationsSidebarListUi();
                }
                else if (_sidebarTab == SidebarTab.Search)
                {
                    UpdateSearchSidebarEmptyState();
                }
            }
        }
    }

    private void DismissSidebarIfOverlay()
    {
        if (_showSidebar && ReaderSplitView.DisplayMode == SplitViewDisplayMode.Overlay)
            SetSidebarVisible(false);
    }

    private (double SidebarWidth, double InspectorWidth) ComputeInlinePaneWidths(double hostWidth)
    {
        if (hostWidth <= 100.0)
            return (Math.Clamp(_preferredSidebarWidth, MinSidebarWidth, MaxSidebarWidth), DefaultInspectorWidth);

        if (_showSidebar && _showInspector)
        {
            double inspectorW = Math.Clamp(
                hostWidth - MinSidebarWidth - MinStageInlineWidth,
                Math.Min(MinInspectorWidth, Math.Max(180.0, hostWidth * 0.36)),
                DefaultInspectorWidth);
            double maxSidebar = GetMaxAllowedInlineSidebarWidth(hostWidth, inspectorW);
            double minSidebar = Math.Min(MinSidebarWidth, maxSidebar);
            double sidebarW = Math.Clamp(_preferredSidebarWidth, minSidebar, maxSidebar);
            return (sidebarW, inspectorW);
        }

        double singlePaneBudget = Math.Max(180.0, Math.Min(hostWidth * 0.48, hostWidth - 180.0));
        double maxSingleSidebar = Math.Min(MaxSidebarWidth, singlePaneBudget);
        double minSingleSidebar = Math.Min(MinSidebarWidth, maxSingleSidebar);
        double singleSidebarW = Math.Clamp(_preferredSidebarWidth, minSingleSidebar, maxSingleSidebar);

        double maxSingleInspector = Math.Min(DefaultInspectorWidth, singlePaneBudget);
        double minSingleInspector = Math.Min(MinInspectorWidth, maxSingleInspector);
        double singleInspectorW = Math.Clamp(DefaultInspectorWidth, minSingleInspector, maxSingleInspector);
        return (singleSidebarW, singleInspectorW);
    }

    private double GetMaxAllowedInlineSidebarWidth(double hostWidth, double activeInspectorWidth)
    {
        if (hostWidth <= 100.0)
            return MaxSidebarWidth;

        if (_showInspector)
        {
            double byStageBudget = Math.Max(180.0, hostWidth - activeInspectorWidth - MinStageInlineWidth);
            return Math.Min(MaxSidebarWidth, Math.Min(Math.Max(MinSidebarWidth, hostWidth * 0.46), byStageBudget));
        }

        double singleBudget = Math.Max(180.0, Math.Min(hostWidth * 0.48, hostWidth - 180.0));
        return Math.Min(MaxSidebarWidth, singleBudget);
    }

    private void UpdateSplitViewAndStageChrome()
    {
        double hostWidth = ReaderSplitView.ActualWidth;
        if (ReaderSplitView.DisplayMode != SplitViewDisplayMode.Inline)
            ReaderSplitView.DisplayMode = SplitViewDisplayMode.Inline;

        SidebarResizer.Visibility = Visibility.Visible;

        (double targetPaneWidth, double targetInspectorWidth) = ComputeInlinePaneWidths(hostWidth);

        if (Math.Abs(ReaderSplitView.OpenPaneLength - targetPaneWidth) >= 0.5)
            ReaderSplitView.OpenPaneLength = targetPaneWidth;

        _suppressSplitViewPaneClosed = true;
        try
        {
            if (ReaderSplitView.IsPaneOpen != _showSidebar)
                ReaderSplitView.IsPaneOpen = _showSidebar;
        }
        finally
        {
            _suppressSplitViewPaneClosed = false;
        }

        InspectorPane.Visibility = _showInspector ? Visibility.Visible : Visibility.Collapsed;
        if (Grid.GetColumn(InspectorPane) != 1)
            Grid.SetColumn(InspectorPane, 1);
        if (InspectorPane.HorizontalAlignment != HorizontalAlignment.Stretch)
            InspectorPane.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (double.IsNaN(InspectorPane.Width) || Math.Abs(InspectorPane.Width - targetInspectorWidth) >= 0.5)
            InspectorPane.Width = targetInspectorWidth;
        if (InspectorFileActionsPanel is not null)
        {
            Orientation desiredActionsOrientation = targetInspectorWidth < 276.0
                ? Orientation.Vertical
                : Orientation.Horizontal;
            if (InspectorFileActionsPanel.Orientation != desiredActionsOrientation)
                InspectorFileActionsPanel.Orientation = desiredActionsOrientation;
        }

        bool insetSidebar = _showSidebar;
        bool insetInspector = _showInspector;
        Thickness desiredBorder = new(insetSidebar ? 1 : 0, 1, insetInspector ? 1 : 0, 0);
        CornerRadius desiredCorner = new(insetSidebar ? 8 : 0, insetInspector ? 8 : 0, 0, 0);
        if (StageFrame.CornerRadius != desiredCorner)
            StageFrame.CornerRadius = desiredCorner;
        if (Stage.CornerRadius != desiredCorner)
            Stage.CornerRadius = desiredCorner;
        if (StageFrame.BorderThickness != desiredBorder)
            StageFrame.BorderThickness = desiredBorder;
    }

    private void ReaderSplitView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isDisposed) return;
        double newWidth = e.NewSize.Width;
        if (newWidth > 0 && newWidth < DualPaneInlineMinWidth && _showSidebar && _showInspector)
        {
            if (_preferInspectorInCompactWidth)
            {
                _showSidebar = false;
                UpdateSidebarChrome();
                if (_document is not null)
                    RestartResizeTimer();
                return;
            }

            _showInspector = false;
            UpdateInspectorChrome();
        }

        UpdateSplitViewAndStageChrome();
        if (_document is not null && (_showSidebar || _showInspector))
            RestartResizeTimer();
    }

    private void ReaderSplitView_PaneClosed(SplitView sender, object args)
    {
        if (_suppressSplitViewPaneClosed || _isDisposed)
            return;
        if (_showSidebar)
        {
            _showSidebar = false;
            UpdateSidebarChrome();
            if (_document is not null)
                RestartResizeTimer();
        }
    }

    private void SidebarResizer_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingSidebarResizer)
        {
            SidebarResizerIndicator.Opacity = 0.5;
            if (AreAnimationsEnabled)
                SidebarResizerIndicator.Scale = new Vector3(1.25f, 1f, 1f);
        }
    }

    private void SidebarResizer_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingSidebarResizer)
        {
            SidebarResizerIndicator.Opacity = 0.0;
            SidebarResizerIndicator.Scale = Vector3.One;
        }
    }

    private void SidebarResizer_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        _preferredSidebarWidth = DefaultSidebarWidth;
        SetSidebarVisible(true);
        UpdateSplitViewAndStageChrome();
        if (_document is not null)
            RestartResizeTimer();
        e.Handled = true;
    }

    private void SidebarResizer_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ReaderSplitView.DisplayMode == SplitViewDisplayMode.Overlay)
            return;
        PointerPoint pt = e.GetCurrentPoint(SidebarResizer);
        if (!pt.Properties.IsLeftButtonPressed)
            return;

        _isDraggingSidebarResizer = true;
        _sidebarSnapCollapsedDuringDrag = false;
        _sidebarResizerPointerId = e.Pointer.PointerId;
        SidebarResizer.CapturePointer(e.Pointer);
        SidebarResizerIndicator.Opacity = 0.95;
        if (AreAnimationsEnabled)
            SidebarResizerIndicator.Scale = new Vector3(1.65f, 1f, 1f);
        e.Handled = true;
    }

    private void SidebarResizer_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingSidebarResizer || e.Pointer.PointerId != _sidebarResizerPointerId)
            return;

        double x = e.GetCurrentPoint(ReaderSplitView).Position.X;
        if (x < SnapCollapseSidebarThreshold)
        {
            if (_showSidebar)
            {
                _sidebarSnapCollapsedDuringDrag = true;
                SetSidebarVisible(false);
            }
            e.Handled = true;
            return;
        }

        if (_sidebarSnapCollapsedDuringDrag && !_showSidebar && x >= SnapReopenSidebarThreshold)
        {
            _sidebarSnapCollapsedDuringDrag = false;
            SetSidebarVisible(true);
        }

        if (_showSidebar)
        {
            double hostWidth = ReaderSplitView.ActualWidth;
            double inspectorW = _showInspector && !double.IsNaN(InspectorPane.Width) && InspectorPane.Width > 0
                ? InspectorPane.Width
                : DefaultInspectorWidth;
            double maxAllowed = GetMaxAllowedInlineSidebarWidth(hostWidth, inspectorW);
            double minAllowed = Math.Min(MinSidebarWidth, maxAllowed);
            double clamped = Math.Clamp(x, minAllowed, maxAllowed);
            if (Math.Abs(clamped - _preferredSidebarWidth) >= 0.5)
            {
                _preferredSidebarWidth = clamped;
                ReaderSplitView.OpenPaneLength = clamped;
            }
        }
        e.Handled = true;
    }

    private void SidebarResizer_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingSidebarResizer || e.Pointer.PointerId != _sidebarResizerPointerId)
            return;
        SidebarResizer.ReleasePointerCapture(e.Pointer);
        EndSidebarResizeDrag();
        e.Handled = true;
    }

    private void SidebarResizer_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        => EndSidebarResizeDrag();

    private void EndSidebarResizeDrag()
    {
        if (!_isDraggingSidebarResizer)
            return;
        _isDraggingSidebarResizer = false;
        _sidebarSnapCollapsedDuringDrag = false;
        SidebarResizerIndicator.Opacity = 0.0;
        SidebarResizerIndicator.Scale = Vector3.One;
        if (_document is not null)
            RestartResizeTimer();
    }

    // ---------------------------------------------------------------------
    // Fluent Motion & tactile micro-interaction helpers
    // ---------------------------------------------------------------------

    private bool AreAnimationsEnabled => !_isDisposed && IsLoaded && !_options.Benchmark && _uiSettings.AnimationsEnabled;

    private void WireInteractiveMotionHandlers()
    {
        WireToolbarIconPressMotion(TopNavigationButton, TopNavigationIcon);
        WireToolbarIconPressMotion(TopInspectorButton, TopInspectorIcon);
        WireFloatingPagerPressMotion(PagedPrevButton);
        WireFloatingPagerPressMotion(PagedNextButton);
    }

    private void WireToolbarIconPressMotion(UIElement hostControl, UIElement iconVisual)
    {
        PointerEventHandler pressed = (_, _) =>
        {
            if (AreAnimationsEnabled)
                iconVisual.Scale = new Vector3(0.86f, 0.86f, 1f);
        };
        PointerEventHandler released = (_, _) => iconVisual.Scale = Vector3.One;

        hostControl.AddHandler(UIElement.PointerPressedEvent, pressed, handledEventsToo: true);
        hostControl.AddHandler(UIElement.PointerReleasedEvent, released, handledEventsToo: true);
        hostControl.AddHandler(UIElement.PointerCaptureLostEvent, released, handledEventsToo: true);
        hostControl.AddHandler(UIElement.PointerCanceledEvent, released, handledEventsToo: true);
        hostControl.PointerExited += (_, _) => iconVisual.Scale = Vector3.One;
    }

    private void WireFloatingPagerPressMotion(Button button)
    {
        PointerEventHandler pressed = (_, _) =>
        {
            if (AreAnimationsEnabled && button.IsEnabled)
                button.Scale = new Vector3(0.92f, 0.92f, 1f);
        };
        PointerEventHandler released = (_, _) =>
        {
            if (!AreAnimationsEnabled || !button.IsEnabled)
            {
                button.Scale = Vector3.One;
                return;
            }
            button.Scale = _hoveredFloatingPagers.Contains(button)
                ? new Vector3(1.06f, 1.06f, 1f)
                : Vector3.One;
        };

        button.AddHandler(UIElement.PointerPressedEvent, pressed, handledEventsToo: true);
        button.AddHandler(UIElement.PointerReleasedEvent, released, handledEventsToo: true);
        button.AddHandler(UIElement.PointerCaptureLostEvent, released, handledEventsToo: true);
        button.AddHandler(UIElement.PointerCanceledEvent, released, handledEventsToo: true);
    }

    private void PagerFloatingButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button)
        {
            _hoveredFloatingPagers.Add(button);
            if (AreAnimationsEnabled && button.IsEnabled)
                button.Scale = new Vector3(1.06f, 1.06f, 1f);
        }
    }

    private void PagerFloatingButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button)
        {
            _hoveredFloatingPagers.Remove(button);
            button.Scale = Vector3.One;
        }
    }

    private static void ResetElementMotionImmediate(UIElement element)
    {
        float preserveZ = element.Translation.Z;
        element.OpacityTransition = null;
        element.TranslationTransition = null;
        element.Opacity = 1.0;
        element.Translation = new Vector3(0f, 0f, preserveZ);
    }

    private void PlayEntranceMicroAnimation(
        UIElement element,
        float offsetX,
        float offsetY,
        double startOpacity = 0.0,
        int durationMs = 170)
    {
        if (!AreAnimationsEnabled)
        {
            ResetElementMotionImmediate(element);
            return;
        }

        int token = _motionTokens.TryGetValue(element, out int prev) ? prev + 1 : 1;
        _motionTokens[element] = token;

        float preserveZ = element.Translation.Z;
        element.OpacityTransition = null;
        element.TranslationTransition = null;
        element.Opacity = startOpacity;
        element.Translation = new Vector3(offsetX, offsetY, preserveZ);

        TimeSpan duration = TimeSpan.FromMilliseconds(durationMs);
        bool enqueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            if (_isDisposed || !_motionTokens.TryGetValue(element, out int current) || current != token)
                return;

            if (!AreAnimationsEnabled)
            {
                ResetElementMotionImmediate(element);
                return;
            }

            element.OpacityTransition = new ScalarTransition { Duration = duration };
            element.TranslationTransition = new Vector3Transition { Duration = duration };
            element.Opacity = 1.0;
            element.Translation = new Vector3(0f, 0f, preserveZ);
        });

        if (!enqueued)
        {
            ResetElementMotionImmediate(element);
        }
    }

    private void FocusReaderStage() => EnsureReaderFocus();

    public void EnsureReaderFocus()
    {
        if (_isDisposed || !IsLoaded || _activeDialog is not null || _activeAnnotationFlyout is not null)
            return;
        if (IsTextInputFocused())
            return;
        Focus(FocusState.Programmatic);
    }

    private bool IsPageBoxFocused()
        => XamlRoot is not null &&
           FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused &&
           IsDescendantOf(focused, PagePager);

    private bool IsPagerInputBoxFocused()
        => XamlRoot is not null &&
           FocusManager.GetFocusedElement(XamlRoot) is TextBox tb &&
           IsDescendantOf(tb, PagePager);

    private bool IsSearchBoxFocused()
        => SidebarSearchBox.FocusState != FocusState.Unfocused;

    private bool IsTextInputFocused()
        => XamlRoot is not null &&
           FocusManager.GetFocusedElement(XamlRoot) is TextBox;

    private bool IsOutlineTreeFocused()
        => XamlRoot is not null &&
           FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused &&
           IsDescendantOf(focused, OutlineTree);

    private bool IsMenuBarFocused()
        => XamlRoot is not null &&
           FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused &&
           (IsDescendantOf(focused, MicrosoftMenuBar) || IsDescendantOf(focused, AppleMenuBar));

    private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        DependencyObject? current = node;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            if (FindDescendant<T>(child) is T nested)
                return nested;
        }
        return null;
    }

    private void FocusGoToPageBox()
    {
        if (_document is null) return;
        if (FindDescendant<TextBox>(PagePagerNumberBox) is TextBox innerTextBox)
        {
            innerTextBox.Focus(FocusState.Keyboard);
            innerTextBox.SelectAll();
            return;
        }
        PagePagerNumberBox.Focus(FocusState.Keyboard);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (FindDescendant<TextBox>(PagePagerNumberBox) is TextBox tb)
                tb.SelectAll();
        });
    }

    private static bool IsModifierDown(VirtualKey key)
        => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0 ||
           (GetKeyState((int)key) & 0x8000) != 0;

    private static VirtualKey ResolveShortcutKey(KeyRoutedEventArgs e)
        => e.Key == (VirtualKey)229 && e.OriginalKey != VirtualKey.None ? e.OriginalKey : e.Key;

    private void MainPage_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        => RoutePreviewKeyDown(e);

    public void RoutePreviewKeyDown(KeyRoutedEventArgs e)
    {
        if (e.Handled || _isDisposed || _activeDialog is not null)
            return;
        if (ReferenceEquals(_lastRoutedKeyArgs, e))
            return;
        _lastRoutedKeyArgs = e;
        _ = HandlePagePreviewKeyDownAsync(e);
    }

    private async Task HandlePagePreviewKeyDownAsync(KeyRoutedEventArgs e)
    {
        if (e.Handled) return;

        VirtualKey key = ResolveShortcutKey(e);
        bool ctrl = IsModifierDown(VirtualKey.Control);
        bool alt = IsModifierDown(VirtualKey.Menu);
        bool shift = IsModifierDown(VirtualKey.Shift);

        if (key == VirtualKey.Escape)
        {
            if (IsMenuBarFocused())
                return;

            if (IsPageBoxFocused())
            {
                SyncPagerControlToCurrentPage();
                ErrorBar.IsOpen = false;
                FocusReaderStage();
                e.Handled = true;
                return;
            }

            if (SidebarSearchBox.FocusState != FocusState.Unfocused)
            {
                FocusReaderStage();
                e.Handled = true;
                return;
            }

            if (_annotToolMode != AnnotationToolMode.None)
            {
                SetAnnotationToolMode(AnnotationToolMode.None);
                e.Handled = true;
                return;
            }

            if (_selectedRanges.Count > 0)
            {
                ClearTextSelection();
                e.Handled = true;
                return;
            }

            if (_showSidebar && ReaderSplitView.DisplayMode == SplitViewDisplayMode.Overlay)
            {
                SetSidebarVisible(false);
                e.Handled = true;
                return;
            }

            if (!string.IsNullOrEmpty(_searchQueryText) || _searchMatches.Count > 0)
            {
                SetSearchQueryText(string.Empty, triggerSearch: true);
                e.Handled = true;
                return;
            }

            if (OwnerWindow is MainWindow mainWin && mainWin.IsFullScreen)
            {
                mainWin.SetFullScreen(false);
                e.Handled = true;
                return;
            }

            if (IsOutlineTreeFocused())
            {
                FocusReaderStage();
                e.Handled = true;
                return;
            }
        }

        // Open PDF: Ctrl+O (Command+O)
        if (ctrl && !alt && !shift && key == VirtualKey.O)
        {
            e.Handled = true;
            OpenButton_Click(this, new RoutedEventArgs());
            return;
        }

        // Save / Save As: Ctrl+S / Ctrl+Shift+S
        if (ctrl && !alt && key == VirtualKey.S)
        {
            if (_document is not null)
            {
                e.Handled = true;
                await SaveDocumentAsync(saveAs: shift);
            }
            return;
        }

        // Details / Inspector Pane: Ctrl+I (Command+I)
        if (ctrl && !alt && !shift && key == VirtualKey.I)
        {
            e.Handled = true;
            ToggleInspectorPane();
            return;
        }

        // Keyboard Shortcuts Dialog: F1
        if (!ctrl && !alt && !shift && key == VirtualKey.F1)
        {
            e.Handled = true;
            await ShowShortcutsDialogAsync();
            return;
        }

        // Close current tab/document: Ctrl+W (delegate to MainWindow tab controller when present)
        if (ctrl && !alt && !shift && key == VirtualKey.W)
        {
            e.Handled = true;
            if (CloseTabRequested is not null)
                CloseTabRequested.Invoke(this);
            else if (_document is not null)
                await CloseDocumentToEmptyStateAsync();
            return;
        }

        // Toggle Theme: Ctrl+Alt+T
        if (ctrl && alt && !shift && key == VirtualKey.T)
        {
            e.Handled = true;
            ThemeButton_Click(this, new RoutedEventArgs());
            return;
        }

        // Toggle Page Color Inversion: Ctrl+Alt+I
        if (ctrl && alt && !shift && key == VirtualKey.I)
        {
            e.Handled = true;
            await ToggleInvertPageColorsAsync();
            return;
        }

        // Sidebar Visibility / Thumbnails / Outline / Annotations: Ctrl+Alt+1 / 2 / 3 / 4
        if (ctrl && alt && !shift && key is VirtualKey.Number1 or VirtualKey.NumberPad1)
        {
            e.Handled = true;
            ToggleSidebar();
            return;
        }
        if (ctrl && alt && !shift && key is VirtualKey.Number2 or VirtualKey.NumberPad2)
        {
            e.Handled = true;
            ActivateOrToggleSidebarTab(SidebarTab.Thumbnails);
            return;
        }
        if (ctrl && alt && !shift && key is VirtualKey.Number3 or VirtualKey.NumberPad3)
        {
            e.Handled = true;
            ActivateOrToggleSidebarTab(SidebarTab.Outline);
            return;
        }
        if (ctrl && alt && !shift && key is VirtualKey.Number4 or VirtualKey.NumberPad4)
        {
            e.Handled = true;
            ActivateOrToggleSidebarTab(SidebarTab.Annotations);
            return;
        }

        // Show / Hide Annotations on Page: Ctrl+Alt+A
        if (ctrl && alt && !shift && key == VirtualKey.A)
        {
            e.Handled = true;
            await SetShowAnnotationsOnPageAsync(!_showAnnotationsOnPage);
            return;
        }

        // Undo / Redo Annotations: Ctrl+Z, Ctrl+Y, Ctrl+Shift+Z (when not typing inside a TextBox)
        if (_document is not null && ctrl && !alt && !IsTextInputFocused())
        {
            if (!shift && key == VirtualKey.Z)
            {
                if (_annotUndoStack.Count > 0)
                {
                    e.Handled = true;
                    await UndoAnnotationAsync();
                }
                return;
            }
            if ((!shift && key == VirtualKey.Y) || (shift && key == VirtualKey.Z))
            {
                if (_annotRedoStack.Count > 0)
                {
                    e.Handled = true;
                    await RedoAnnotationAsync();
                }
                return;
            }
        }

        // Annotation creation shortcuts: Ctrl+Shift+H/U/K/N, Ctrl+Alt+N
        if (_document is not null && ctrl && shift && !alt && !IsTextInputFocused())
        {
            if (key == VirtualKey.H)
            {
                e.Handled = true;
                MenuAnnotHighlight_Click(this, new RoutedEventArgs());
                return;
            }
            if (key == VirtualKey.U)
            {
                e.Handled = true;
                MenuAnnotUnderline_Click(this, new RoutedEventArgs());
                return;
            }
            if (key == VirtualKey.K)
            {
                e.Handled = true;
                MenuAnnotStrikeOut_Click(this, new RoutedEventArgs());
                return;
            }
            if (key == VirtualKey.N)
            {
                e.Handled = true;
                MenuAnnotPlaceNote_Click(this, new RoutedEventArgs());
                return;
            }
        }
        if (_document is not null && ctrl && alt && !shift && key == VirtualKey.N && !IsTextInputFocused())
        {
            e.Handled = true;
            MenuAnnotHighlightWithNote_Click(this, new RoutedEventArgs());
            return;
        }

        // Find / Full-text Search in Sidebar: Ctrl+F
        if (ctrl && !alt && !shift && key == VirtualKey.F)
        {
            e.Handled = true;
            OpenSidebarSearch();
            return;
        }

        // Use Selection for Find: Ctrl+E
        if (ctrl && !alt && !shift && key == VirtualKey.E && !IsTextInputFocused())
        {
            if (_document is not null && _selectedRanges.Count > 0)
            {
                e.Handled = true;
                await UseSelectionForFindAsync();
            }
            return;
        }

        // Next / Prev Search Match: F3 / Shift+F3
        if (!ctrl && !alt && key == VirtualKey.F3)
        {
            if (_document is not null)
            {
                if (_searchMatches.Count > 0)
                {
                    e.Handled = true;
                    await StepSearchMatchAsync(shift ? -1 : +1);
                }
                else if (!string.IsNullOrWhiteSpace(_searchQueryText))
                {
                    e.Handled = true;
                    await ExecuteSearchAsync(_searchQueryText);
                }
            }
            return;
        }

        // View Modes: Ctrl+1 Continuous, Ctrl+2 Single, Ctrl+3 Double, Ctrl+4 DoubleContinuous
        if (ctrl && !alt && !shift &&
            key is VirtualKey.Number1 or VirtualKey.NumberPad1
                or VirtualKey.Number2 or VirtualKey.NumberPad2
                or VirtualKey.Number3 or VirtualKey.NumberPad3
                or VirtualKey.Number4 or VirtualKey.NumberPad4)
        {
            ViewMode targetMode = key switch
            {
                VirtualKey.Number1 or VirtualKey.NumberPad1 => ViewMode.Continuous,
                VirtualKey.Number2 or VirtualKey.NumberPad2 => ViewMode.Single,
                VirtualKey.Number3 or VirtualKey.NumberPad3 => ViewMode.Double,
                _ => ViewMode.DoubleContinuous
            };

            e.Handled = true;
            if (_document is null)
            {
                _viewMode = targetMode;
                UpdateModeButtons();
            }
            else if (_viewMode != targetMode)
            {
                try { await SwitchViewModeAsync(targetMode); }
                catch (Exception ex)
                {
                    ShowError("无法切换视图", ex.Message);
                    UpdateModeButtons();
                }
            }
            return;
        }

        // Go to Page: Ctrl+Alt+G (Option+Command+G) or Ctrl+G (find-next when search bar open)
        if (ctrl && alt && !shift && key == VirtualKey.G)
        {
            if (_document is not null)
            {
                e.Handled = true;
                if (_menuBarStandard == MenuBarStandard.Apple)
                    await ShowGoToPageDialogAsync();
                else
                    FocusGoToPageBox();
            }
            return;
        }
        if (ctrl && !alt && key == VirtualKey.G)
        {
            if (_document is not null)
            {
                e.Handled = true;
                if (_menuBarStandard == MenuBarStandard.Microsoft)
                {
                    if (!shift)
                        FocusGoToPageBox();
                }
                else if (((_showSidebar && _sidebarTab == SidebarTab.Search) || _searchMatches.Count > 0) &&
                    _searchMatches.Count > 0)
                {
                    await StepSearchMatchAsync(shift ? -1 : +1);
                }
                else if (!shift)
                {
                    FocusGoToPageBox();
                }
            }
            return;
        }

        if (_document is null) return;

        // Copy / Select-All when not typing inside a TextBox
        if (ctrl && !alt && !shift && !IsTextInputFocused())
        {
            if (key == VirtualKey.C && _selectedRanges.Count > 0)
            {
                e.Handled = true;
                await CopySelectionToClipboardAsync();
                return;
            }
            if (key == VirtualKey.A)
            {
                e.Handled = true;
                await SelectAllOnCurrentPageAsync();
                return;
            }
        }

        // Back / Forward navigation history: Alt+Left/Right or Ctrl+[ / Ctrl+]
        if ((alt && !ctrl && !shift && key == VirtualKey.Left && !IsMenuBarFocused()) ||
            (ctrl && !alt && !shift && key == VirtualKeyOpenBracket))
        {
            if (_backStack.Count > 0)
            {
                e.Handled = true;
                await GoBackAsync();
            }
            return;
        }
        if ((alt && !ctrl && !shift && key == VirtualKey.Right && !IsMenuBarFocused()) ||
            (ctrl && !alt && !shift && key == VirtualKeyCloseBracket))
        {
            if (_forwardStack.Count > 0)
            {
                e.Handled = true;
                await GoForwardAsync();
            }
            return;
        }

        // Zoom shortcuts: Ctrl+= / Ctrl++ / Ctrl+- / Ctrl+0 / Ctrl+8 / Ctrl+9
        if (ctrl && !alt)
        {
            if (key is VirtualKeyOemPlus or VirtualKey.Add)
            {
                e.Handled = true;
                await StepZoomAsync(+1);
                return;
            }
            if (key is VirtualKeyOemMinus or VirtualKey.Subtract)
            {
                e.Handled = true;
                await StepZoomAsync(-1);
                return;
            }
            if (!shift && key is VirtualKey.Number0 or VirtualKey.NumberPad0)
            {
                e.Handled = true;
                await ApplyZoomAsync(PageZoomMode.ActualSize, 1.0);
                return;
            }
            if (!shift && key is VirtualKey.Number8 or VirtualKey.NumberPad8)
            {
                e.Handled = true;
                await ApplyZoomAsync(PageZoomMode.FitWidth, 1.0);
                return;
            }
            if (!shift && key is VirtualKey.Number9 or VirtualKey.NumberPad9)
            {
                e.Handled = true;
                PageZoomMode nextFit = _zoomMode switch
                {
                    PageZoomMode.Fit => PageZoomMode.FitPage,
                    PageZoomMode.FitPage => PageZoomMode.FitWidth,
                    PageZoomMode.FitWidth => PageZoomMode.Fit,
                    _ => PageZoomMode.Fit
                };
                await ApplyZoomAsync(nextFit, 1.0);
                return;
            }
        }

        if (IsTextInputFocused()) return;

        // Previous / Next Page anywhere: Alt+Up / Alt+Down (Option+Up / Option+Down)
        if (alt && !ctrl && !shift && key == VirtualKey.Up && !IsMenuBarFocused())
        {
            e.Handled = true;
            await StepPageAsync(-1);
            return;
        }
        if (alt && !ctrl && !shift && key == VirtualKey.Down && !IsMenuBarFocused())
        {
            e.Handled = true;
            await StepPageAsync(+1);
            return;
        }

        // First / Last Page anywhere: Ctrl+Up / Ctrl+Down (Command+Up / Command+Down)
        if (ctrl && !alt && !shift && key == VirtualKey.Up)
        {
            e.Handled = true;
            await NavigateWithHistoryAsync(0, 0.0, animate: false);
            return;
        }
        if (ctrl && !alt && !shift && key == VirtualKey.Down)
        {
            e.Handled = true;
            await NavigateWithHistoryAsync(_document.PageCount - 1, 0.0, animate: false);
            return;
        }

        // Let OutlineTree / MenuBar / PagePager buttons handle unmodified arrows, Space, Home, End while focused.
        if (IsOutlineTreeFocused() || IsMenuBarFocused() || IsPageBoxFocused()) return;

        if (!ctrl && !alt)
        {
            if (key == VirtualKey.Home && !shift)
            {
                e.Handled = true;
                await NavigateWithHistoryAsync(0, 0.0, animate: false);
                return;
            }
            if (key == VirtualKey.End && !shift)
            {
                e.Handled = true;
                await NavigateWithHistoryAsync(_document.PageCount - 1, 0.0, animate: false);
                return;
            }

            if (key == VirtualKey.Space || (!shift && key is VirtualKey.PageDown or VirtualKey.PageUp))
            {
                int direction = (key == VirtualKey.PageUp || (key == VirtualKey.Space && shift)) ? -1 : 1;
                e.Handled = true;
                await StepScreenOrPageAsync(direction);
                return;
            }

            if (!shift && key is VirtualKey.Up or VirtualKey.Down)
            {
                int direction = key == VirtualKey.Up ? -1 : 1;
                e.Handled = true;
                if (IsContinuousActive)
                {
                    ScrollViewerByDelta(ContinuousScroller, 0, direction * 72);
                }
                else if (PagedScroller.ScrollableHeight > 2)
                {
                    ScrollViewerByDelta(PagedScroller, 0, direction * 64);
                }
                else
                {
                    await StepPageAsync(direction);
                }
                return;
            }

            if (!shift && key is VirtualKey.Left or VirtualKey.Right)
            {
                int direction = key == VirtualKey.Left ? -1 : 1;
                e.Handled = true;
                if (IsContinuousActive)
                {
                    if (ContinuousScroller.ScrollableWidth > 2)
                        ScrollViewerByDelta(ContinuousScroller, direction * 72, 0);
                    else
                        await StepPageAsync(direction);
                }
                else if (PagedScroller.ScrollableWidth > 2)
                {
                    ScrollViewerByDelta(PagedScroller, direction * 64, 0);
                }
                else
                {
                    await StepPageAsync(direction);
                }
                return;
            }
        }
    }

    private static void ScrollViewerByDelta(ScrollViewer scroller, double deltaX, double deltaY)
    {
        double? targetX = deltaX != 0
            ? Math.Clamp(scroller.HorizontalOffset + deltaX, 0, Math.Max(0, scroller.ScrollableWidth))
            : null;
        double? targetY = deltaY != 0
            ? Math.Clamp(scroller.VerticalOffset + deltaY, 0, Math.Max(0, scroller.ScrollableHeight))
            : null;
        scroller.ChangeView(targetX, targetY, null, disableAnimation: true);
    }

    private async Task StepScreenOrPageAsync(int direction)
    {
        if (_document is null) return;

        if (IsContinuousActive)
        {
            double step = Math.Max(120, ContinuousScroller.ViewportHeight * 0.88);
            ScrollViewerByDelta(ContinuousScroller, 0, direction * step);
            return;
        }

        if (PagedScroller.ScrollableHeight > 2)
        {
            bool atBoundary = direction < 0
                ? PagedScroller.VerticalOffset <= 2
                : PagedScroller.VerticalOffset >= PagedScroller.ScrollableHeight - 2;
            if (!atBoundary)
            {
                double step = Math.Max(80, PagedScroller.ViewportHeight * 0.85);
                ScrollViewerByDelta(PagedScroller, 0, direction * step);
                return;
            }
        }

        await StepPageAsync(direction);
        if (direction < 0 && PagedScroller.ScrollableHeight > 2)
        {
            PagedScroller.UpdateLayout();
            PagedScroller.ChangeView(null, PagedScroller.ScrollableHeight, null, disableAnimation: true);
        }
    }

    private async void ZoomInButton_Click(object sender, RoutedEventArgs e)
    {
        try { await StepZoomAsync(+1); }
        catch (Exception ex) { ShowError("无法放大页面", ex.Message); }
    }

    private async void ZoomOutButton_Click(object sender, RoutedEventArgs e)
    {
        try { await StepZoomAsync(-1); }
        catch (Exception ex) { ShowError("无法缩小页面", ex.Message); }
    }

    private async void ZoomResetButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_zoomMode is PageZoomMode.Fit or PageZoomMode.FitPage or PageZoomMode.FitWidth)
                await ApplyZoomAsync(PageZoomMode.ActualSize, 1.0);
            else
                await ApplyZoomAsync(PageZoomMode.Fit, 1.0);
        }
        catch (Exception ex) { ShowError("无法重置缩放", ex.Message); }
    }

    private double GetCurrentEffectiveZoomScale()
    {
        if (_document is null || _document.PageCount == 0)
            return 1.0;
        if (_zoomMode == PageZoomMode.ActualSize)
            return 1.0;
        if (_zoomMode == PageZoomMode.Custom)
            return _zoomFactor;

        PdfPageInfo page = _document.Pages[Math.Clamp(_currentPage, 0, _document.PageCount - 1)];
        double baseDipWidth = Math.Max(1.0, page.WidthPoints * PdfPointToDip);
        if (IsContinuousActive)
        {
            (double w, _) = ComputeContinuousPageSize(page);
            return Math.Clamp(w / baseDipWidth, MinZoomFactor, MaxZoomFactor);
        }

        (_, int right) = _viewMode == ViewMode.Double
            ? GetSpreadPairForPage(_currentPage, _document.PageCount, _coverPageAlone)
            : (_currentPage, -1);
        bool singleSheet = _viewMode == ViewMode.Single || right < 0;
        (double fitWidth, _) = ComputePagedPageDisplaySize(page, singleSheet);
        return Math.Clamp(fitWidth / baseDipWidth, MinZoomFactor, MaxZoomFactor);
    }

    private void UpdateZoomChrome()
    {
        bool hasDoc = _document is not null;
        bool isActual = hasDoc && _zoomMode == PageZoomMode.ActualSize;
        bool isFit = hasDoc && _zoomMode == PageZoomMode.Fit;
        bool isFitPage = hasDoc && _zoomMode == PageZoomMode.FitPage;
        bool isFitWidth = hasDoc && _zoomMode == PageZoomMode.FitWidth;

        MsMenuViewZoomIn.IsEnabled = hasDoc;
        MsMenuViewZoomOut.IsEnabled = hasDoc;
        MsMenuViewActualSize.IsEnabled = hasDoc;
        MsMenuViewFit.IsEnabled = hasDoc;
        MsMenuViewFitPage.IsEnabled = hasDoc;
        MsMenuViewFitWidth.IsEnabled = hasDoc;

        MsMenuViewActualSize.IsChecked = isActual;
        MsMenuViewFit.IsChecked = isFit;
        MsMenuViewFitPage.IsChecked = isFitPage;
        MsMenuViewFitWidth.IsChecked = isFitWidth;

        AppleMenuViewZoomIn.IsEnabled = hasDoc;
        AppleMenuViewZoomOut.IsEnabled = hasDoc;
        AppleMenuViewActualSize.IsEnabled = hasDoc;
        AppleMenuViewFit.IsEnabled = hasDoc;
        AppleMenuViewFitPage.IsEnabled = hasDoc;
        AppleMenuViewFitWidth.IsEnabled = hasDoc;

        AppleMenuViewActualSize.IsChecked = isActual;
        AppleMenuViewFit.IsChecked = isFit;
        AppleMenuViewFitPage.IsChecked = isFitPage;
        AppleMenuViewFitWidth.IsChecked = isFitWidth;
        RefreshInspectorLiveContextFields();
    }

    private void SyncScrollerOpticalZoomLimits()
    {
        double scale = _isOpticalPinchActive ? _pinchBaseZoomScale : GetCurrentEffectiveZoomScale();
        float minOpt = (float)Math.Clamp(MinZoomFactor / Math.Max(0.01, scale), 0.10, 1.0);
        float maxOpt = (float)Math.Clamp(MaxZoomFactor / Math.Max(0.01, scale), 1.0, 10.0);
        SetOpticalLimits(ContinuousScroller, minOpt, maxOpt);
        SetOpticalLimits(PagedScroller, minOpt, maxOpt);

        static void SetOpticalLimits(ScrollViewer scroller, float minOpt, float maxOpt)
        {
            if (minOpt > scroller.MaxZoomFactor)
            {
                scroller.MaxZoomFactor = maxOpt;
                scroller.MinZoomFactor = minOpt;
            }
            else
            {
                scroller.MinZoomFactor = minOpt;
                scroller.MaxZoomFactor = maxOpt;
            }
        }
    }

    private void ResetOpticalZoomIfNeeded()
    {
        _pinchCommitTimer?.Stop();
        _isOpticalPinchActive = false;

        bool needContinuous = Math.Abs(ContinuousScroller.ZoomFactor - 1.0f) > 0.001f;
        bool needPaged = Math.Abs(PagedScroller.ZoomFactor - 1.0f) > 0.001f;
        if (!needContinuous && !needPaged)
            return;

        _isCommittingOpticalZoom = true;
        try
        {
            if (needContinuous)
                ContinuousScroller.ChangeView(null, null, 1.0f, disableAnimation: true);
            if (needPaged)
                PagedScroller.ChangeView(null, null, 1.0f, disableAnimation: true);
        }
        finally
        {
            _isCommittingOpticalZoom = false;
        }
    }

    private async Task StepZoomAsync(int direction)
    {
        if (_document is null) return;
        double current = _isOpticalPinchActive
            ? Math.Clamp(_pinchBaseZoomScale * (IsContinuousActive ? ContinuousScroller.ZoomFactor : PagedScroller.ZoomFactor), MinZoomFactor, MaxZoomFactor)
            : GetCurrentEffectiveZoomScale();
        double next = direction > 0 ? current * ZoomStepRatio : current / ZoomStepRatio;
        await ApplyZoomAsync(PageZoomMode.Custom, next);
    }

    private async Task ApplyZoomAsync(PageZoomMode mode, double factor)
    {
        if (_document is null) return;

        _zoomDebounceTimer?.Stop();
        ResetOpticalZoomIfNeeded();

        if (IsContinuousActive)
        {
            VisualCenterAnchor anchor = CaptureVisualCenterAnchor(1.0f);
            _zoomMode = mode;
            _zoomFactor = Math.Clamp(factor, MinZoomFactor, MaxZoomFactor);
            UpdateZoomChrome();

            if (ApplyContinuousLayout(force: false, clearExistingSources: false, deferRasterization: false))
            {
                RestoreVisualCenterAnchor(anchor, resetOpticalZoom: false);
                HandleScrollChanged();
            }
            else
            {
                ScheduleDetailTileRefresh();
            }
            SyncScrollerOpticalZoomLimits();
        }
        else
        {
            VisualCenterAnchor anchor = CaptureVisualCenterAnchor(1.0f);
            _zoomMode = mode;
            _zoomFactor = Math.Clamp(factor, MinZoomFactor, MaxZoomFactor);
            UpdateZoomChrome();

            bool resetToOrigin = mode is PageZoomMode.Fit or PageZoomMode.FitPage;
            await RenderPagedAsync(clearExistingSources: false, resetScroll: resetToOrigin,
                centerAnchor: resetToOrigin ? null : anchor);
            SyncScrollerOpticalZoomLimits();
        }
    }

    private void ScrollerContent_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        TryHandleCtrlWheelZoom(e);
    }

    private void Stage_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(e, _lastZoomWheelArgs)) return;
        TryHandleCtrlWheelZoom(e);
    }

    private void TryHandleCtrlWheelZoom(PointerRoutedEventArgs e)
    {
        if (_document is null || _isOpticalPinchActive) return;
        bool ctrl = (e.KeyModifiers & VirtualKeyModifiers.Control) != 0 || IsModifierDown(VirtualKey.Control);
        bool alt = (e.KeyModifiers & VirtualKeyModifiers.Menu) != 0 || IsModifierDown(VirtualKey.Menu);
        if (!ctrl || alt) return;

        int delta = e.GetCurrentPoint(Stage).Properties.MouseWheelDelta;
        if (delta == 0) return;

        _lastZoomWheelArgs = e;
        e.Handled = true;
        ResetOpticalZoomIfNeeded();

        double current = GetCurrentEffectiveZoomScale();
        double next = Math.Clamp(current * Math.Pow(ZoomStepRatio, delta / 120.0), MinZoomFactor, MaxZoomFactor);
        ApplySmoothPreviewZoomToCenter(next);
    }

    private void ApplySmoothPreviewZoomToCenter(double targetZoomFactor)
    {
        if (_document is null) return;
        _tileEpoch++;

        if (IsContinuousActive)
        {
            VisualCenterAnchor anchor = CaptureVisualCenterAnchor(1.0f);
            _zoomMode = PageZoomMode.Custom;
            _zoomFactor = targetZoomFactor;
            UpdateZoomChrome();
            SyncScrollerOpticalZoomLimits();

            if (ApplyContinuousLayout(force: false, clearExistingSources: false, deferRasterization: true))
                RestoreVisualCenterAnchor(anchor, resetOpticalZoom: false);
        }
        else
        {
            VisualCenterAnchor anchor = CaptureVisualCenterAnchor(1.0f);
            _zoomMode = PageZoomMode.Custom;
            _zoomFactor = targetZoomFactor;
            UpdateZoomChrome();
            SyncScrollerOpticalZoomLimits();

            int count = _document.PageCount;
            int left = Math.Clamp(_currentPage, 0, count - 1);
            int right = _viewMode == ViewMode.Double ? GetSpreadPairForPage(left, count, _coverPageAlone).Right : -1;
            bool singleSheet = _viewMode == ViewMode.Single || right < 0;

            _pagedEpoch++;
            ApplyPagedGeometry(left, right, singleSheet);
            RestoreVisualCenterAnchor(anchor, resetOpticalZoom: false);
        }

        _zoomDebounceTimer?.Stop();
        _zoomDebounceTimer?.Start();
    }

    private async void ZoomDebounceTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_document is null) return;
        try
        {
            if (IsContinuousActive)
            {
                HandleScrollChanged();
            }
            else
            {
                await RenderPagedAsync(clearExistingSources: false, resetScroll: false);
            }
        }
        catch (Exception ex)
        {
            ShowError("缩放渲染失败", ex.Message);
        }
    }

    private async void PinchCommitTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            await CommitOpticalPinchZoomAsync();
        }
        catch (Exception ex)
        {
            ShowError("手势缩放失败", ex.Message);
        }
    }

    private async Task CommitOpticalPinchZoomAsync()
    {
        if (_document is null || _isCommittingOpticalZoom)
            return;

        ScrollViewer scroller = IsContinuousActive ? ContinuousScroller : PagedScroller;
        float z = scroller.ZoomFactor;
        _isOpticalPinchActive = false;

        if (Math.Abs(z - 1.0f) <= 0.001f)
        {
            UpdateZoomChrome();
            SyncScrollerOpticalZoomLimits();
            if (IsContinuousActive)
                HandleScrollChanged();
            else
                ScheduleDetailTileRefresh();
            return;
        }

        double targetScale = Math.Clamp(_pinchBaseZoomScale * z, MinZoomFactor, MaxZoomFactor);
        _isCommittingOpticalZoom = true;
        try
        {
            if (IsContinuousActive)
            {
                VisualCenterAnchor anchor = CaptureVisualCenterAnchor(z);
                _zoomMode = PageZoomMode.Custom;
                _zoomFactor = targetScale;
                UpdateZoomChrome();

                ApplyContinuousLayout(force: false, clearExistingSources: false, deferRasterization: false);
                RestoreVisualCenterAnchor(anchor, resetOpticalZoom: true);
                SyncScrollerOpticalZoomLimits();
            }
            else
            {
                VisualCenterAnchor anchor = CaptureVisualCenterAnchor(z);
                _zoomMode = PageZoomMode.Custom;
                _zoomFactor = targetScale;
                UpdateZoomChrome();

                int count = _document.PageCount;
                int left = Math.Clamp(_currentPage, 0, count - 1);
                int right = _viewMode == ViewMode.Double ? GetSpreadPairForPage(left, count, _coverPageAlone).Right : -1;
                bool singleSheet = _viewMode == ViewMode.Single || right < 0;

                ApplyPagedGeometry(left, right, singleSheet);
                RestoreVisualCenterAnchor(anchor, resetOpticalZoom: true);
                SyncScrollerOpticalZoomLimits();
            }
        }
        finally
        {
            _isCommittingOpticalZoom = false;
        }

        if (IsContinuousActive)
            HandleScrollChanged();
        else
            await RenderPagedAsync(clearExistingSources: false, resetScroll: false, centerAnchor: null);
    }

    private async void Stage_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_document is null) return;
        PointerPointProperties props = e.GetCurrentPoint(Stage).Properties;
        if (props.IsXButton1Pressed && _backStack.Count > 0)
        {
            e.Handled = true;
            try { await GoBackAsync(); }
            catch (Exception ex) { ShowError("无法后退", ex.Message); }
        }
        else if (props.IsXButton2Pressed && _forwardStack.Count > 0)
        {
            e.Handled = true;
            try { await GoForwardAsync(); }
            catch (Exception ex) { ShowError("无法前进", ex.Message); }
        }
    }

    private async void PagedHost_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_document is null || IsContinuousActive) return;
        bool ctrl = (e.KeyModifiers & VirtualKeyModifiers.Control) != 0 || IsModifierDown(VirtualKey.Control);
        if (ctrl) return;
        if (_zoomMode is not (PageZoomMode.Fit or PageZoomMode.FitPage) && PagedScroller.ScrollableHeight > 2) return;

        int delta = e.GetCurrentPoint(PagedHost).Properties.MouseWheelDelta;
        if (delta == 0) return;

        _wheelRemainder += delta;
        if (Math.Abs(_wheelRemainder) < 120) return;
        int direction = _wheelRemainder > 0 ? -1 : 1;
        _wheelRemainder = 0;
        e.Handled = true;
        await StepPageAsync(direction);
    }

    // ---------------------------------------------------------------------
    // Continuous mode layout + lazy flicker-free rendering
    // ---------------------------------------------------------------------

    private (double Width, double Height) ComputeContinuousPageSize(PdfPageInfo info)
    {
        double aspect = Math.Clamp(info.AspectRatio, 0.01, 100.0);
        double width;

        if (_zoomMode is PageZoomMode.ActualSize or PageZoomMode.Custom)
        {
            double scale = _zoomMode == PageZoomMode.ActualSize ? 1.0 : _zoomFactor;
            width = Math.Max(40, info.WidthPoints * PdfPointToDip * scale);
        }
        else if (_zoomMode == PageZoomMode.FitPage)
        {
            double availW = _viewMode == ViewMode.DoubleContinuous
                ? Math.Max(120, (Stage.ActualWidth - 72 - ContinuousPageSpacing) / 2.0)
                : Math.Max(160, Stage.ActualWidth - 56);
            double availH = Math.Max(160, Stage.ActualHeight - 56);
            (width, _) = FitPageToBox(info, availW, availH);
        }
        else if (_zoomMode == PageZoomMode.FitWidth)
        {
            width = _viewMode == ViewMode.DoubleContinuous
                ? Math.Max(120, (Stage.ActualWidth - 72 - ContinuousPageSpacing) / 2.0)
                : Math.Max(160, Stage.ActualWidth - 56);
        }
        else if (_viewMode == ViewMode.DoubleContinuous)
        {
            double colAvailW = Math.Max(120, (Stage.ActualWidth - 72 - ContinuousPageSpacing) / 2.0);
            double availH = Math.Max(160, Stage.ActualHeight - 36);
            bool isLandscape = info.WidthPoints > info.HeightPoints * 1.15f;
            width = isLandscape
                ? Math.Max(120, Math.Min(colAvailW, availH / aspect))
                : Math.Min(920, colAvailW);
        }
        else
        {
            double availW = Math.Max(160, Stage.ActualWidth - 56);
            double availH = Math.Max(160, Stage.ActualHeight - 36);
            bool isLandscape = info.WidthPoints > info.HeightPoints * 1.15f;
            width = isLandscape
                ? Math.Max(160, Math.Min(availW, availH / aspect))
                : Math.Min(1360, availW);
        }

        double height = width * aspect;
        if (height > MaxContinuousPageHeightDip)
        {
            height = MaxContinuousPageHeightDip;
            width = Math.Max(40, height / aspect);
        }
        return (width, height);
    }

    private (double MaxRowWidth, double TargetRowWidth) GetContinuousRowWidths(int pageIndex)
    {
        if (_pages.Count == 0)
            return (0, 0);

        pageIndex = Math.Clamp(pageIndex, 0, _pages.Count - 1);
        if (_viewMode != ViewMode.DoubleContinuous)
        {
            double maxW = 0;
            for (int i = 0; i < _pages.Count; i++)
            {
                if (_pages[i].Width > maxW)
                    maxW = _pages[i].Width;
            }
            return (maxW, _pages[pageIndex].Width);
        }

        double maxSpreadW = 0;
        double targetSpreadW = _pages[pageIndex].Width;
        for (int i = 0; i < _spreadRows.Count; i++)
        {
            PdfSpreadRowVm row = _spreadRows[i];
            double w = row.Right is not null
                ? row.Left.Width + ContinuousPageSpacing + row.Right.Width
                : row.Left.Width;
            if (w > maxSpreadW)
                maxSpreadW = w;
            if (row.Left.PageIndex == pageIndex || row.Right?.PageIndex == pageIndex)
                targetSpreadW = w;
        }
        return (maxSpreadW, targetSpreadW);
    }

    private ContinuousCenterAnchor CaptureContinuousViewportCenter(float opticalZoom = 1.0f)
    {
        if (_document is null || !_continuousLayoutValid || _pages.Count == 0 || _pageBottoms.Count == 0)
            return new ContinuousCenterAnchor(Math.Clamp(_currentPage, 0, Math.Max(0, _pages.Count - 1)), 0.5, 0, 0.5);

        double z = Math.Max(0.05, opticalZoom);
        double vw = ContinuousScroller.ViewportWidth > 1 ? ContinuousScroller.ViewportWidth : Math.Max(1, Stage.ActualWidth);
        double vh = ContinuousScroller.ViewportHeight > 1 ? ContinuousScroller.ViewportHeight : Math.Max(1, Stage.ActualHeight);
        double totalUnscaledH = _pageBottoms[^1] + 40.0;

        double unscaledCenterY = totalUnscaledH * z <= vh + 0.5
            ? (_pageTops[0] + _pageBottoms[^1]) * 0.5
            : (ContinuousScroller.VerticalOffset + vh * 0.5) / z;

        int pageIdx = FindFirstPageWithBottomAbove(unscaledCenterY);
        double verticalRatio;
        double gapOffsetDip;
        if (unscaledCenterY < _pageTops[pageIdx])
        {
            verticalRatio = 0.0;
            gapOffsetDip = unscaledCenterY - _pageTops[pageIdx];
        }
        else if (unscaledCenterY > _pageBottoms[pageIdx])
        {
            verticalRatio = 1.0;
            gapOffsetDip = unscaledCenterY - _pageBottoms[pageIdx];
        }
        else
        {
            double rh = Math.Max(1.0, _pageBottoms[pageIdx] - _pageTops[pageIdx]);
            verticalRatio = Math.Clamp((unscaledCenterY - _pageTops[pageIdx]) / rh, 0.0, 1.0);
            gapOffsetDip = 0.0;
        }

        (double maxRowW, double rowW) = GetContinuousRowWidths(pageIdx);
        double oldUnscaledExtentW = Math.Max(vw, maxRowW);
        double rowHorizRatio = 0.5;
        if (oldUnscaledExtentW * z > vw + 0.5 && rowW > 1.0)
        {
            double oldRowLeftX = Math.Max(0.0, (oldUnscaledExtentW - rowW) * 0.5);
            double unscaledCenterX = (ContinuousScroller.HorizontalOffset + vw * 0.5) / z;
            rowHorizRatio = Math.Clamp((unscaledCenterX - oldRowLeftX) / rowW, 0.0, 1.0);
        }

        return new ContinuousCenterAnchor(pageIdx, verticalRatio, gapOffsetDip, rowHorizRatio);
    }

    private void RestoreContinuousViewportCenter(ContinuousCenterAnchor anchor, bool resetOpticalZoom)
    {
        if (_document is null || _pages.Count == 0 || _pageBottoms.Count == 0)
            return;

        ContinuousScroller.UpdateLayout();

        int pageIdx = Math.Clamp(anchor.PageIndex, 0, _pages.Count - 1);
        double vw = ContinuousScroller.ViewportWidth > 1 ? ContinuousScroller.ViewportWidth : Math.Max(1, Stage.ActualWidth);
        double vh = ContinuousScroller.ViewportHeight > 1 ? ContinuousScroller.ViewportHeight : Math.Max(1, Stage.ActualHeight);

        (double newMaxRowW, double newRowW) = GetContinuousRowWidths(pageIdx);
        double newUnscaledExtentW = Math.Max(vw, newMaxRowW);
        double newUnscaledExtentH = Math.Max(vh, _pageBottoms[^1] + 40.0);
        double newScrollableW = Math.Max(0.0, newUnscaledExtentW - vw);
        double newScrollableH = Math.Max(0.0, newUnscaledExtentH - vh);

        double newRowLeftX = Math.Max(0.0, (newUnscaledExtentW - newRowW) * 0.5);
        double newCenterX = newRowLeftX + anchor.RowHorizRatio * newRowW;
        double newRowH = Math.Max(1.0, _pageBottoms[pageIdx] - _pageTops[pageIdx]);
        double newCenterY = _pageTops[pageIdx] + newRowH * anchor.VerticalRatio + anchor.GapOffsetDip;

        double targetX = newScrollableW > 0.5 ? Math.Clamp(newCenterX - vw * 0.5, 0.0, newScrollableW) : 0.0;
        double targetY = newScrollableH > 0.5 ? Math.Clamp(newCenterY - vh * 0.5, 0.0, newScrollableH) : 0.0;

        ContinuousScroller.ChangeView(targetX, targetY, resetOpticalZoom ? 1.0f : null, disableAnimation: true);
    }

    private (double SpreadW, double SpreadH, double MarginTotal) GetCurrentPagedSpreadDimensions()
    {
        double spreadW = _pagedLayoutRightWidth > 0
            ? _pagedLayoutLeftWidth + 20.0 + _pagedLayoutRightWidth
            : _pagedLayoutLeftWidth;
        double spreadH = Math.Max(_pagedLayoutLeftHeight, _pagedLayoutRightHeight);
        double marginTotal = SpreadHost.Margin.Left + SpreadHost.Margin.Right;
        return (spreadW, spreadH, marginTotal);
    }

    private PagedCenterAnchor CapturePagedViewportCenter(float opticalZoom = 1.0f)
    {
        double z = Math.Max(0.05, opticalZoom);
        double vw = PagedScroller.ViewportWidth > 1 ? PagedScroller.ViewportWidth : Math.Max(1, Stage.ActualWidth);
        double vh = PagedScroller.ViewportHeight > 1 ? PagedScroller.ViewportHeight : Math.Max(1, Stage.ActualHeight);
        (double spreadW, double spreadH, double marginTotal) = GetCurrentPagedSpreadDimensions();
        if (spreadW <= 1 || spreadH <= 1)
            return new PagedCenterAnchor(0.5, 0.5);

        double oldUnscaledExtentW = Math.Max(vw, spreadW + marginTotal);
        double oldUnscaledExtentH = Math.Max(vh, spreadH + marginTotal);

        double horizRatio = 0.5;
        if (oldUnscaledExtentW * z > vw + 0.5)
        {
            double oldLeftX = (oldUnscaledExtentW - spreadW) * 0.5;
            double unscaledCenterX = (PagedScroller.HorizontalOffset + vw * 0.5) / z;
            horizRatio = Math.Clamp((unscaledCenterX - oldLeftX) / spreadW, 0.0, 1.0);
        }

        double vertRatio = 0.5;
        if (oldUnscaledExtentH * z > vh + 0.5)
        {
            double oldTopY = (oldUnscaledExtentH - spreadH) * 0.5;
            double unscaledCenterY = (PagedScroller.VerticalOffset + vh * 0.5) / z;
            vertRatio = Math.Clamp((unscaledCenterY - oldTopY) / spreadH, 0.0, 1.0);
        }

        return new PagedCenterAnchor(horizRatio, vertRatio);
    }

    private void RestorePagedViewportCenter(PagedCenterAnchor anchor, bool resetOpticalZoom)
    {
        PagedScroller.UpdateLayout();

        double vw = PagedScroller.ViewportWidth > 1 ? PagedScroller.ViewportWidth : Math.Max(1, Stage.ActualWidth);
        double vh = PagedScroller.ViewportHeight > 1 ? PagedScroller.ViewportHeight : Math.Max(1, Stage.ActualHeight);
        (double newSpreadW, double newSpreadH, double newMarginTotal) = GetCurrentPagedSpreadDimensions();

        double newUnscaledExtentW = Math.Max(vw, newSpreadW + newMarginTotal);
        double newUnscaledExtentH = Math.Max(vh, newSpreadH + newMarginTotal);
        double newScrollableW = Math.Max(0.0, newUnscaledExtentW - vw);
        double newScrollableH = Math.Max(0.0, newUnscaledExtentH - vh);

        double newLeftX = (newUnscaledExtentW - newSpreadW) * 0.5;
        double newTopY = (newUnscaledExtentH - newSpreadH) * 0.5;

        double targetX = newScrollableW > 0.5
            ? Math.Clamp(newLeftX + anchor.HorizRatio * newSpreadW - vw * 0.5, 0.0, newScrollableW)
            : 0.0;
        double targetY = newScrollableH > 0.5
            ? Math.Clamp(newTopY + anchor.VertRatio * newSpreadH - vh * 0.5, 0.0, newScrollableH)
            : 0.0;

        PagedScroller.ChangeView(targetX, targetY, resetOpticalZoom ? 1.0f : null, disableAnimation: true);
    }

    private PdfPageSurface? FindActiveSurfaceByPageIndex(int pageIndex)
    {
        foreach (PdfPageSurface surface in _activeSurfaces)
        {
            if (surface.PageVm?.PageIndex == pageIndex)
                return surface;
        }
        return null;
    }

    private VisualCenterAnchor CaptureVisualCenterAnchor(float opticalZoom = 1.0f)
    {
        ContinuousCenterAnchor continuousFallback = IsContinuousActive
            ? CaptureContinuousViewportCenter(opticalZoom)
            : default;
        PagedCenterAnchor pagedFallback = !IsContinuousActive
            ? CapturePagedViewportCenter(opticalZoom)
            : default;

        if (_document is null || Stage.ActualWidth <= 1 || Stage.ActualHeight <= 1)
        {
            return new VisualCenterAnchor(
                HasSurface: false,
                PageIndex: Math.Clamp(_currentPage, 0, Math.Max(0, _pages.Count - 1)),
                NormX: 0.5, ExtraGapX: 0, NormY: 0.5, ExtraGapY: 0,
                ContinuousFallback: continuousFallback,
                PagedFallback: pagedFallback);
        }

        Point stageCenter = new(Stage.ActualWidth * 0.5, Stage.ActualHeight * 0.5);
        PdfPageSurface? bestSurface = null;
        double bestDistSq = double.MaxValue;

        foreach (PdfPageSurface surface in _activeSurfaces)
        {
            if (surface.PageVm is null || surface.ActualWidth <= 1 || surface.ActualHeight <= 1)
                continue;
            Rect bounds;
            try
            {
                bounds = surface.TransformToVisual(Stage)
                    .TransformBounds(new Rect(0, 0, surface.ActualWidth, surface.ActualHeight));
            }
            catch
            {
                continue;
            }

            if (bounds.Contains(stageCenter))
            {
                bestSurface = surface;
                break;
            }

            double dx = stageCenter.X < bounds.Left ? bounds.Left - stageCenter.X : (stageCenter.X > bounds.Right ? stageCenter.X - bounds.Right : 0);
            double dy = stageCenter.Y < bounds.Top ? bounds.Top - stageCenter.Y : (stageCenter.Y > bounds.Bottom ? stageCenter.Y - bounds.Bottom : 0);
            double distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestSurface = surface;
            }
        }

        if (bestSurface?.PageVm is not PdfPageVm bestVm)
        {
            return new VisualCenterAnchor(
                HasSurface: false,
                PageIndex: Math.Clamp(_currentPage, 0, Math.Max(0, _pages.Count - 1)),
                NormX: 0.5, ExtraGapX: 0, NormY: 0.5, ExtraGapY: 0,
                ContinuousFallback: continuousFallback,
                PagedFallback: pagedFallback);
        }

        Point localPt;
        try
        {
            localPt = Stage.TransformToVisual(bestSurface).TransformPoint(stageCenter);
        }
        catch
        {
            return new VisualCenterAnchor(
                HasSurface: false,
                PageIndex: bestVm.PageIndex,
                NormX: 0.5, ExtraGapX: 0, NormY: 0.5, ExtraGapY: 0,
                ContinuousFallback: continuousFallback,
                PagedFallback: pagedFallback);
        }

        double w = Math.Max(1.0, bestSurface.ActualWidth);
        double h = Math.Max(1.0, bestSurface.ActualHeight);

        double clampedX = Math.Clamp(localPt.X, 0.0, w);
        double clampedY = Math.Clamp(localPt.Y, 0.0, h);
        double normX = clampedX / w;
        double normY = clampedY / h;
        double extraGapX = localPt.X - clampedX;
        double extraGapY = localPt.Y - clampedY;

        return new VisualCenterAnchor(
            HasSurface: true,
            PageIndex: bestVm.PageIndex,
            NormX: normX,
            ExtraGapX: extraGapX,
            NormY: normY,
            ExtraGapY: extraGapY,
            ContinuousFallback: continuousFallback,
            PagedFallback: pagedFallback);
    }

    private void RestoreVisualCenterAnchor(VisualCenterAnchor anchor, bool resetOpticalZoom)
    {
        if (_document is null || _pages.Count == 0)
            return;

        int seq = ++_zoomAnchorSeq;
        ScrollViewer scroller = IsContinuousActive ? ContinuousScroller : PagedScroller;
        FrameworkElement contentRoot = IsContinuousActive ? ContinuousContentRoot : PagedContentRoot;
        scroller.UpdateLayout();

        bool restoredFromSurface = false;
        if (anchor.HasSurface)
        {
            PdfPageSurface? targetSurface = FindActiveSurfaceByPageIndex(anchor.PageIndex);
            if (targetSurface is not null && targetSurface.ActualWidth > 1 && targetSurface.ActualHeight > 1)
            {
                try
                {
                    Point targetLocal = new(
                        anchor.NormX * targetSurface.ActualWidth + anchor.ExtraGapX,
                        anchor.NormY * targetSurface.ActualHeight + anchor.ExtraGapY);
                    Point ptInContent = targetSurface.TransformToVisual(contentRoot).TransformPoint(targetLocal);

                    double vw = scroller.ViewportWidth > 1 ? scroller.ViewportWidth : Math.Max(1, Stage.ActualWidth);
                    double vh = scroller.ViewportHeight > 1 ? scroller.ViewportHeight : Math.Max(1, Stage.ActualHeight);
                    double maxScrollX = Math.Max(scroller.ScrollableWidth, Math.Max(0.0, contentRoot.ActualWidth - vw));
                    double maxScrollY = Math.Max(scroller.ScrollableHeight, Math.Max(0.0, contentRoot.ActualHeight - vh));

                    double targetX = maxScrollX > 0.5 ? Math.Clamp(ptInContent.X - vw * 0.5, 0.0, maxScrollX) : 0.0;
                    double targetY = maxScrollY > 0.5 ? Math.Clamp(ptInContent.Y - vh * 0.5, 0.0, maxScrollY) : 0.0;
                    scroller.ChangeView(targetX, targetY, resetOpticalZoom ? 1.0f : null, disableAnimation: true);
                    restoredFromSurface = true;
                }
                catch
                {
                    restoredFromSurface = false;
                }
            }
        }

        if (!restoredFromSurface)
        {
            if (IsContinuousActive)
                RestoreContinuousViewportCenter(anchor.ContinuousFallback, resetOpticalZoom);
            else
                RestorePagedViewportCenter(anchor.PagedFallback, resetOpticalZoom);
        }

        if (anchor.HasSurface)
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, () => ApplyPostLayoutCenterCorrection(seq, anchor));
    }

    private void ApplyPostLayoutCenterCorrection(int seq, VisualCenterAnchor anchor)
    {
        if (_document is null || _isOpticalPinchActive || _isCommittingOpticalZoom ||
            seq != _zoomAnchorSeq || !anchor.HasSurface)
            return;

        if (Stage.ActualWidth <= 1 || Stage.ActualHeight <= 1)
            return;

        PdfPageSurface? targetSurface = FindActiveSurfaceByPageIndex(anchor.PageIndex);
        if (targetSurface is null || targetSurface.ActualWidth <= 1 || targetSurface.ActualHeight <= 1)
            return;

        Point actualStagePt;
        try
        {
            Point targetLocal = new(
                anchor.NormX * targetSurface.ActualWidth + anchor.ExtraGapX,
                anchor.NormY * targetSurface.ActualHeight + anchor.ExtraGapY);
            actualStagePt = targetSurface.TransformToVisual(Stage).TransformPoint(targetLocal);
        }
        catch
        {
            return;
        }

        ScrollViewer scroller = IsContinuousActive ? ContinuousScroller : PagedScroller;
        double errX = actualStagePt.X - Stage.ActualWidth * 0.5;
        double errY = actualStagePt.Y - Stage.ActualHeight * 0.5;

        bool needX = Math.Abs(errX) > 1.0 && scroller.ScrollableWidth > 0.5;
        bool needY = Math.Abs(errY) > 1.0 && scroller.ScrollableHeight > 0.5;
        if (!needX && !needY)
            return;

        double? targetX = needX ? Math.Clamp(scroller.HorizontalOffset + errX, 0.0, scroller.ScrollableWidth) : null;
        double? targetY = needY ? Math.Clamp(scroller.VerticalOffset + errY, 0.0, scroller.ScrollableHeight) : null;
        scroller.ChangeView(targetX, targetY, null, disableAnimation: true);

        if (IsContinuousActive)
            HandleScrollChanged();
    }

    private bool ApplyContinuousLayout(
        bool force, bool clearExistingSources = false, bool deferRasterization = false)
    {
        if (_document is null || _pages.Count == 0 || !IsContinuousActive) return false;
        if (Stage.ActualWidth < 32) return false;

        double stageW = Stage.ActualWidth;
        double stageH = Stage.ActualHeight;
        bool changed = force ||
                       !_continuousLayoutValid ||
                       _layoutViewMode != _viewMode ||
                       _layoutCoverPageAlone != _coverPageAlone ||
                       _zoomMode != _layoutZoomMode ||
                       Math.Abs(_zoomFactor - _layoutZoomFactor) > 0.001 ||
                       Math.Abs(stageW - _layoutStageWidth) > 0.5 ||
                       Math.Abs(stageH - _layoutStageHeight) > 0.5 ||
                       Math.Abs(_rasterScale - _layoutRasterScale) > 0.001;
        if (!changed) return false;

        bool structureChanged = force ||
                                _layoutViewMode != _viewMode ||
                                _layoutCoverPageAlone != _coverPageAlone ||
                                _spreadRows.Count == 0;

        _layoutEpoch++;
        _tileEpoch++;
        _renderQueue.Clear();
        _inflight.Clear();
        _failedPages.Clear();
        _errorShownForEpoch = false;
        _layoutStageWidth = stageW;
        _layoutStageHeight = stageH;
        _layoutRasterScale = _rasterScale;
        _layoutZoomMode = _zoomMode;
        _layoutZoomFactor = _zoomFactor;
        _layoutViewMode = _viewMode;
        _layoutCoverPageAlone = _coverPageAlone;
        _continuousLayoutValid = true;

        if (clearExistingSources)
            ClearAllContinuousPageSources();

        for (int i = 0; i < _pages.Count; i++)
        {
            (double width, double height) = ComputeContinuousPageSize(_document.Pages[i]);
            (int pixelWidth, int pixelHeight) = ComputePagePixels(width, height, _rasterScale);
            _pages[i].SetLayout(width, height, pixelWidth, pixelHeight);
        }

        RebuildPagePositions(rebuildSpreadRows: structureChanged);

        if (_viewMode == ViewMode.DoubleContinuous)
        {
            Repeater.Visibility = Visibility.Collapsed;
            SpreadRepeater.Visibility = Visibility.Visible;
            if (structureChanged || SpreadRepeater.ItemsSource is null)
                SpreadRepeater.ItemsSource = _spreadRows.ToArray();
            else
                SpreadRepeater.InvalidateMeasure();
        }
        else
        {
            SpreadRepeater.Visibility = Visibility.Collapsed;
            Repeater.Visibility = Visibility.Visible;
            if (force || Repeater.ItemsSource is null)
                Repeater.ItemsSource = _pages.ToArray();
            else
                Repeater.InvalidateMeasure();
        }

        if (!deferRasterization)
            ScheduleDetailTileRefresh();

        return true;
    }

    private static (int Width, int Height) ComputePagePixels(double dipWidth, double dipHeight, double rasterScale)
    {
        double width = dipWidth * rasterScale;
        double height = dipHeight * rasterScale;
        const double maxDimension = 4096;
        double shrink = 1;
        if (width > maxDimension) shrink = Math.Min(shrink, maxDimension / width);
        if (height > maxDimension) shrink = Math.Min(shrink, maxDimension / height);
        return (Math.Max(1, (int)Math.Round(width * shrink)), Math.Max(1, (int)Math.Round(height * shrink)));
    }

    private void RebuildPagePositions(bool rebuildSpreadRows = true)
    {
        _pageTops.Clear();
        _pageBottoms.Clear();

        if (_viewMode != ViewMode.DoubleContinuous)
        {
            _spreadRows.Clear();
            double y = ContinuousTopMargin;
            foreach (PdfPageVm page in _pages)
            {
                _pageTops.Add(y);
                _pageBottoms.Add(y + page.Height);
                y += page.Height + ContinuousPageSpacing;
            }
            return;
        }

        int count = _pages.Count;
        for (int p = 0; p < count; p++)
        {
            _pageTops.Add(0);
            _pageBottoms.Add(0);
        }

        if (rebuildSpreadRows || _spreadRows.Count == 0)
        {
            _spreadRows.Clear();
            double rowY = ContinuousTopMargin;
            int idx = 0;
            while (idx < count)
            {
                PdfPageVm left = _pages[idx];
                PdfPageVm? right = null;
                if (!(_coverPageAlone && idx == 0) && idx + 1 < count)
                    right = _pages[idx + 1];

                double rowHeight = right is not null ? Math.Max(left.Height, right.Height) : left.Height;
                _spreadRows.Add(new PdfSpreadRowVm { Left = left, Right = right, RowHeight = rowHeight });

                _pageTops[left.PageIndex] = rowY;
                _pageBottoms[left.PageIndex] = rowY + rowHeight;
                if (right is not null)
                {
                    _pageTops[right.PageIndex] = rowY;
                    _pageBottoms[right.PageIndex] = rowY + rowHeight;
                    idx += 2;
                }
                else
                {
                    idx += 1;
                }

                rowY += rowHeight + ContinuousPageSpacing;
            }
        }
        else
        {
            double rowY = ContinuousTopMargin;
            for (int r = 0; r < _spreadRows.Count; r++)
            {
                PdfSpreadRowVm row = _spreadRows[r];
                double rowHeight = row.Right is not null
                    ? Math.Max(row.Left.Height, row.Right.Height)
                    : row.Left.Height;
                row.RowHeight = rowHeight;

                _pageTops[row.Left.PageIndex] = rowY;
                _pageBottoms[row.Left.PageIndex] = rowY + rowHeight;
                if (row.Right is not null)
                {
                    _pageTops[row.Right.PageIndex] = rowY;
                    _pageBottoms[row.Right.PageIndex] = rowY + rowHeight;
                }

                rowY += rowHeight + ContinuousPageSpacing;
            }
        }
    }

    private async Task RestoreAnchorAsync(int pageIndex, double pageRatio, bool animate)
    {
        if (_document is null || _pages.Count == 0 || !IsContinuousActive) return;
        pageIndex = Math.Clamp(pageIndex, 0, _pages.Count - 1);
        pageRatio = Math.Clamp(pageRatio, 0, 1);

        await Task.Delay(20);
        if (_document is null || !IsContinuousActive || !_continuousLayoutValid) return;

        ContinuousScroller.UpdateLayout();
        double rowHeight = Math.Max(1, _pageBottoms[pageIndex] - _pageTops[pageIndex]);
        double target = _pageTops[pageIndex] + rowHeight * pageRatio;
        target = Math.Clamp(target, 0, Math.Max(0, ContinuousScroller.ScrollableHeight));
        ContinuousScroller.ChangeView(null, target, null, disableAnimation: true);
        _currentPage = pageIndex;
        UpdatePageChrome();
        HandleScrollChanged();
    }

    private (int Page, double Ratio) CaptureAnchor()
    {
        if (_document is null || !_continuousLayoutValid || _pages.Count == 0)
            return (_currentPage, 0);

        int pageIndex = Math.Clamp(_currentPage, 0, _pages.Count - 1);
        double rowHeight = _pageBottoms[pageIndex] - _pageTops[pageIndex];
        double ratio = rowHeight > 0
            ? Math.Clamp((ContinuousScroller.VerticalOffset - _pageTops[pageIndex]) / rowHeight, 0, 1)
            : 0;
        return (pageIndex, ratio);
    }

    private void ContinuousScroller_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_isCommittingOpticalZoom || _document is null)
            return;

        float z = ContinuousScroller.ZoomFactor;
        if (Math.Abs(z - 1.0f) > 0.001f || _isOpticalPinchActive)
        {
            if (!_isOpticalPinchActive)
            {
                _isOpticalPinchActive = true;
                _pinchBaseZoomScale = GetCurrentEffectiveZoomScale();
                if (_isPointerPressedOnPage && _capturedSurface is not null)
                    ReleaseSurfacePointerCapture(null);
            }

            if (_pageBottoms.Count > 0)
            {
                _currentPage = FindFirstPageWithBottomAbove((ContinuousScroller.VerticalOffset + 24.0) / Math.Max(0.05, z));
                UpdatePageChrome();
            }

            if (_pinchCommitTimer is not null)
            {
                _pinchCommitTimer.Stop();
                _pinchCommitTimer.Interval = TimeSpan.FromMilliseconds(e.IsIntermediate ? 140 : 16);
                _pinchCommitTimer.Start();
            }
            return;
        }

        HandleScrollChanged();
    }

    private void PagedScroller_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_isCommittingOpticalZoom || _document is null)
            return;

        float z = PagedScroller.ZoomFactor;
        if (Math.Abs(z - 1.0f) > 0.001f || _isOpticalPinchActive)
        {
            if (!_isOpticalPinchActive)
            {
                _isOpticalPinchActive = true;
                _pinchBaseZoomScale = GetCurrentEffectiveZoomScale();
                if (_isPointerPressedOnPage && _capturedSurface is not null)
                    ReleaseSurfacePointerCapture(null);
            }

            if (_pinchCommitTimer is not null)
            {
                _pinchCommitTimer.Stop();
                _pinchCommitTimer.Interval = TimeSpan.FromMilliseconds(e.IsIntermediate ? 140 : 16);
                _pinchCommitTimer.Start();
            }
            return;
        }

        ScheduleDetailTileRefresh();
    }

    private void HandleScrollChanged()
    {
        if (_document is null || !IsContinuousActive || !_continuousLayoutValid) return;
        _currentPage = ComputeCurrentPageFromScroll();
        UpdatePageChrome();
        SyncSidebarSelectionToCurrentPage(scrollIntoView: false);
        RefreshRenderWindow();
        ScheduleDetailTileRefresh();
    }

    private int FindFirstPageWithBottomAbove(double y)
    {
        int lo = 0;
        int hi = _pageBottoms.Count - 1;
        int ans = hi;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_pageBottoms[mid] > y)
            {
                ans = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return Math.Clamp(ans, 0, Math.Max(0, _pages.Count - 1));
    }

    private int ComputeCurrentPageFromScroll()
    {
        if (_pages.Count == 0) return 0;
        return FindFirstPageWithBottomAbove(ContinuousScroller.VerticalOffset + 24);
    }

    private bool TryGetVisibleRange(out int first, out int last)
    {
        first = -1;
        last = -1;
        if (_pages.Count == 0) return false;

        double top = ContinuousScroller.VerticalOffset;
        double bottom = top + Math.Max(1, ContinuousScroller.ViewportHeight);
        int startIdx = FindFirstPageWithBottomAbove(top);
        for (int i = startIdx; i < _pages.Count; i++)
        {
            if (_pageTops[i] >= bottom) break;
            if (_pageBottoms[i] <= top) continue;
            if (first < 0) first = i;
            last = i;
        }

        if (first < 0)
        {
            first = last = ComputeCurrentPageFromScroll();
        }
        return true;
    }

    private void RefreshRenderWindow()
    {
        if (_document is null || !IsContinuousActive || !_continuousLayoutValid)
            return;
        if (!TryGetVisibleRange(out int first, out int last)) return;

        _visibleFirst = first;
        _visibleLast = last;
        int lookBehind = _viewMode == ViewMode.DoubleContinuous ? 2 : 1;
        int lookAhead = _viewMode == ViewMode.DoubleContinuous ? 4 : 2;
        _visibleStart = Math.Max(0, first - lookBehind);
        _visibleEnd = Math.Min(_pages.Count - 1, last + lookAhead);

        _renderQueue.Clear();
        for (int i = _visibleStart; i <= _visibleEnd; i++)
        {
            if (_pages[i].HasCurrentResolutionSource) continue;
            if (_inflight.Contains(i) || _failedPages.Contains(i)) continue;
            _renderQueue.Add(i);
            _ = EnsureInteractiveDataAsync(i);
        }
        for (int i = first; i <= last; i++)
            _ = EnsureInteractiveDataAsync(i);

        double viewportCenter = ContinuousScroller.VerticalOffset + ContinuousScroller.ViewportHeight / 2;
        _renderQueue.Sort((a, b) => Priority(a).CompareTo(Priority(b)));
        if (!_pumpRunning && _renderQueue.Count > 0)
            _ = PumpRenderQueueAsync();
        TrimReadyPages();

        double Priority(int index)
        {
            double pageCenter = (_pageTops[index] + _pageBottoms[index]) / 2;
            double score = Math.Abs(pageCenter - viewportCenter);
            if (_pages[index].Source is not null) score += 20_000; // unrendered visible pages beat sharpness upgrades
            if (index > last) score += 100_000; // visible pages always win over prefetch
            else if (index < first) score += 500; // below-viewport prefetch is more valuable
            return score;
        }
    }

    private async Task PumpRenderQueueAsync()
    {
        if (_pumpRunning) return;
        _pumpRunning = true;
        try
        {
            while (_document is not null && IsContinuousActive && _renderQueue.Count > 0)
            {
                int index = _renderQueue[0];
                _renderQueue.RemoveAt(0);
                if (index < 0 || index >= _pages.Count) continue;
                PdfPageVm page = _pages[index];
                if (page.HasCurrentResolutionSource || _inflight.Contains(index) || _failedPages.Contains(index))
                    continue;

                _inflight.Add(index);
                int epoch = _layoutEpoch;
                PdfiumDocument document = _document;
                bool dark = _invertPageColors;
                bool showAnnots = _showAnnotationsOnPage;
                int pixelWidth = page.PixelWidth;
                int pixelHeight = page.PixelHeight;
                PooledPageBitmap? rendered = null;
                try
                {
                    RenderResult result = await Task.Run(() =>
                    {
                        if (IsStaleContinuousWorker(epoch, document, index))
                            return new RenderResult(null, 0);
                        var stopwatch = Stopwatch.StartNew();
                        PooledPageBitmap? pooled = document.TryRenderPagePooled(
                            index, pixelWidth, pixelHeight, dark,
                            () => IsStaleContinuousWorker(epoch, document, index),
                            showAnnotations: showAnnots);
                        stopwatch.Stop();
                        return new RenderResult(pooled, stopwatch.Elapsed.TotalMilliseconds);
                    });
                    rendered = result.Bitmap;
                    if (rendered is null || IsStaleContinuous(epoch, document) ||
                        index < _visibleStart || index > _visibleEnd ||
                        pixelWidth != page.PixelWidth || pixelHeight != page.PixelHeight)
                        continue;

                    _renderTimes.Add(result.Milliseconds);
                    WriteableBitmap bitmap = BitmapFactory.CreateWriteableBitmap(rendered);
                    SetPageSource(index, bitmap, pixelWidth, pixelHeight, rendered.ByteLength);
                    TrimReadyPages();
                    ScheduleDetailTileRefresh();
                }
                catch (Exception ex)
                {
                    if (!IsStaleContinuous(epoch, document))
                    {
                        _failedPages.Add(index);
                        if (!_errorShownForEpoch)
                        {
                            _errorShownForEpoch = true;
                            ShowError("页面渲染失败", ex.Message);
                        }
                    }
                }
                finally
                {
                    rendered?.Dispose();
                    _inflight.Remove(index);
                }
            }
        }
        finally
        {
            _pumpRunning = false;
            if (_document is not null && IsContinuousActive && _renderQueue.Count > 0)
                _ = PumpRenderQueueAsync();
        }
    }

    private bool IsStaleContinuous(int epoch, PdfiumDocument document)
        => epoch != _layoutEpoch || !ReferenceEquals(document, _document) || !IsContinuousActive;

    private bool IsStaleContinuousWorker(int epoch, PdfiumDocument document, int pageIndex)
        => epoch != Volatile.Read(ref _layoutEpoch)
           || !ReferenceEquals(document, Volatile.Read(ref _document))
           || !IsContinuousMode(_viewMode)
           || pageIndex < Volatile.Read(ref _visibleStart)
           || pageIndex > Volatile.Read(ref _visibleEnd);

    private void SetPageSource(int index, ImageSource? source, int renderedPxW, int renderedPxH, long byteCount)
    {
        if (index < 0 || index >= _pages.Count) return;

        if (_readyPageBytes.TryGetValue(index, out long previousBytes))
            _totalReadyBytes -= previousBytes;

        if (source is null)
        {
            _readyPageBytes.Remove(index);
        }
        else
        {
            _readyPageBytes[index] = byteCount;
            _totalReadyBytes += byteCount;
        }

        _pages[index].SetSource(source, renderedPxW, renderedPxH);
    }

    private void ClearAllContinuousPageSources()
    {
        if (_readyPageBytes.Count == 0) return;
        foreach (int index in _readyPageBytes.Keys.ToArray())
        {
            if (index >= 0 && index < _pages.Count)
                _pages[index].SetSource(null, 0, 0);
        }
        _readyPageBytes.Clear();
        _totalReadyBytes = 0;
    }

    private void ClearPageSourcesKeeping(int keepA, int keepB)
    {
        foreach (int index in _readyPageBytes.Keys.ToArray())
        {
            if (index == keepA || index == keepB) continue;
            SetPageSource(index, null, 0, 0, 0);
        }
    }

    private void TrimReadyPages(int maxPages = MaxReadyPages, long maxBytes = MaxReadyPixelBytes)
    {
        if (!IsContinuousActive) return;

        while (_readyPageBytes.Count > maxPages || _totalReadyBytes > maxBytes)
        {
            int victim = -1;
            int bestDistance = -1;
            foreach (KeyValuePair<int, long> entry in _readyPageBytes)
            {
                int idx = entry.Key;
                if (idx >= _visibleStart && idx <= _visibleEnd) continue;
                int distance = Math.Abs(idx - _currentPage);
                if (distance > bestDistance)
                {
                    bestDistance = distance;
                    victim = idx;
                }
            }

            // If pixel byte budget is still exceeded (e.g. huge 4K pages), allow evicting
            // prefetch pages outside the strictly visible range [_visibleFirst.._visibleLast].
            if (victim < 0 && _totalReadyBytes > maxBytes)
            {
                foreach (KeyValuePair<int, long> entry in _readyPageBytes)
                {
                    int idx = entry.Key;
                    if (idx >= _visibleFirst && idx <= _visibleLast) continue;
                    int distance = Math.Abs(idx - _currentPage);
                    if (distance > bestDistance)
                    {
                        bestDistance = distance;
                        victim = idx;
                    }
                }
            }

            if (victim < 0) return;
            SetPageSource(victim, null, 0, 0, 0);
        }
    }

    // ---------------------------------------------------------------------
    // Paged (single / double) rendering
    // ---------------------------------------------------------------------

    private (int PixelWidth, int PixelHeight) ApplyPagedGeometry(int left, int right, bool singleSheet)
    {
        if (_document is null) return (1, 1);

        (double leftDisplayWidth, double leftDisplayHeight) =
            ComputePagedPageDisplaySize(_document.Pages[left], singleSheet);
        (int leftPxW, int leftPxH) = ComputePagePixels(leftDisplayWidth, leftDisplayHeight, _rasterScale);
        _pages[left].SetLayout(leftDisplayWidth, leftDisplayHeight, leftPxW, leftPxH);

        SpreadHost.Margin = _zoomMode is PageZoomMode.Fit or PageZoomMode.FitPage ? new Thickness(0) : new Thickness(24);
        LeftPageBorder.Width = leftDisplayWidth;
        LeftPageBorder.Height = leftDisplayHeight;
        LeftPageBorder.Visibility = Visibility.Visible;
        if (!ReferenceEquals(LeftPageSurface.DataContext, _pages[left]))
            LeftPageSurface.DataContext = _pages[left];

        _pagedLayoutLeftWidth = leftDisplayWidth;
        _pagedLayoutLeftHeight = leftDisplayHeight;

        if (right >= 0)
        {
            (double rightDisplayWidth, double rightDisplayHeight) =
                ComputePagedPageDisplaySize(_document.Pages[right], singleSheet);
            (int rightPxW, int rightPxH) = ComputePagePixels(rightDisplayWidth, rightDisplayHeight, _rasterScale);
            _pages[right].SetLayout(rightDisplayWidth, rightDisplayHeight, rightPxW, rightPxH);

            RightPageBorder.Width = rightDisplayWidth;
            RightPageBorder.Height = rightDisplayHeight;
            RightPageBorder.Visibility = Visibility.Visible;
            if (!ReferenceEquals(RightPageSurface.DataContext, _pages[right]))
                RightPageSurface.DataContext = _pages[right];
            _pagedLayoutRightWidth = rightDisplayWidth;
            _pagedLayoutRightHeight = rightDisplayHeight;
            return (rightPxW, rightPxH);
        }

        _pagedLayoutRightWidth = 0;
        _pagedLayoutRightHeight = 0;
        RightPageBorder.Visibility = Visibility.Collapsed;
        RightPageSurface.DataContext = null;
        return (0, 0);
    }

    private async Task RenderPagedAsync(
        bool clearExistingSources = false,
        bool resetScroll = true,
        VisualCenterAnchor? centerAnchor = null)
    {
        if (_document is null || IsContinuousActive) return;

        int epoch = ++_pagedEpoch;
        _layoutEpoch++;
        _tileEpoch++;
        _renderQueue.Clear();
        PdfiumDocument document = _document;
        int count = document.PageCount;

        int left = Math.Clamp(_currentPage, 0, count - 1);
        int right = -1;
        if (_viewMode == ViewMode.Double)
            (left, right) = GetSpreadPairForPage(left, count, _coverPageAlone);
        _currentPage = left;
        UpdatePageChrome();
        UpdateZoomChrome();
        SyncSidebarSelectionToCurrentPage(scrollIntoView: false);

        if (clearExistingSources)
            ClearPageSourcesKeeping(-1, -1);
        else
            ClearPageSourcesKeeping(left, right);

        bool singleSheet = _viewMode == ViewMode.Single || right < 0;
        (int rightPixelWidth, int rightPixelHeight) = ApplyPagedGeometry(left, right, singleSheet);
        if (centerAnchor is VisualCenterAnchor anchor)
            RestoreVisualCenterAnchor(anchor, resetOpticalZoom: false);
        else if (resetScroll)
            PagedScroller.ChangeView(0, 0, null, disableAnimation: true);

        _ = EnsureInteractiveDataAsync(left);
        if (right >= 0) _ = EnsureInteractiveDataAsync(right);

        int leftPixelWidth = _pages[left].PixelWidth;
        int leftPixelHeight = _pages[left].PixelHeight;

        Task<(ImageSource? Source, int ByteLength)>? leftTask = !_pages[left].HasCurrentResolutionSource
            ? RenderPagedSourceAsync(document, left, leftPixelWidth, leftPixelHeight, _invertPageColors, epoch)
            : null;
        Task<(ImageSource? Source, int ByteLength)>? rightTask = right >= 0 && !_pages[right].HasCurrentResolutionSource
            ? RenderPagedSourceAsync(document, right, rightPixelWidth, rightPixelHeight, _invertPageColors, epoch)
            : null;

        try
        {
            if (leftTask is not null)
            {
                (ImageSource? leftSource, int leftBytes) = await leftTask;
                if (IsStalePaged(epoch, document)) return;
                if (leftSource is not null)
                    SetPageSource(left, leftSource, leftPixelWidth, leftPixelHeight, leftBytes);
            }
            if (rightTask is not null && right >= 0)
            {
                (ImageSource? rightSource, int rightBytes) = await rightTask;
                if (IsStalePaged(epoch, document)) return;
                if (rightSource is not null)
                    SetPageSource(right, rightSource, rightPixelWidth, rightPixelHeight, rightBytes);
            }
        }
        catch (Exception ex)
        {
            if (!IsStalePaged(epoch, document))
                ShowError("页面渲染失败", ex.Message);
        }

        UpdatePageChrome();
        ScheduleDetailTileRefresh();
    }

    private (double MaxWidth, double MaxHeight) GetPagedFitBoxBounds(bool singleSheet)
    {
        double stageWidth = Math.Max(1, Stage.ActualWidth);
        double stageHeight = Math.Max(1, Stage.ActualHeight);
        double maxWidth = singleSheet
            ? Math.Max(80, stageWidth - 160)
            : Math.Max(80, (stageWidth - 180) / 2);
        double maxHeight = Math.Max(80, stageHeight - 110);
        return (maxWidth, maxHeight);
    }

    private (double Width, double Height) ComputePagedPageDisplaySize(PdfPageInfo page, bool singleSheet)
    {
        if (_zoomMode is PageZoomMode.Fit or PageZoomMode.FitPage)
        {
            (double maxWidth, double maxHeight) = GetPagedFitBoxBounds(singleSheet);
            return FitPageToBox(page, maxWidth, maxHeight);
        }

        double aspect = Math.Clamp(page.AspectRatio, 0.01, 100.0);
        if (_zoomMode == PageZoomMode.FitWidth)
        {
            (double maxWidth, _) = GetPagedFitBoxBounds(singleSheet);
            double fitW = Math.Max(80, maxWidth);
            return (fitW, Math.Max(40, fitW * aspect));
        }

        double scale = _zoomMode == PageZoomMode.ActualSize ? 1.0 : _zoomFactor;
        double width = Math.Max(40, page.WidthPoints * PdfPointToDip * scale);
        double height = Math.Max(40, width * aspect);
        return (width, height);
    }

    private static (double Width, double Height) FitPageToBox(PdfPageInfo page, double maxWidth, double maxHeight)
    {
        double aspect = Math.Clamp(page.AspectRatio, 0.01, 100.0);
        double width = Math.Max(1, Math.Min(maxWidth, maxHeight / aspect));
        double height = Math.Max(1, width * aspect);
        return (width, height);
    }

    private async Task<(ImageSource? Source, int ByteLength)> RenderPagedSourceAsync(
        PdfiumDocument document, int pageIndex, int pixelWidth, int pixelHeight, bool dark, int epoch)
    {
        bool showAnnots = _showAnnotationsOnPage;
        RenderResult result = await Task.Run(() =>
        {
            if (IsStalePagedWorker(epoch, document))
                return new RenderResult(null, 0);
            var stopwatch = Stopwatch.StartNew();
            PooledPageBitmap? pooled = document.TryRenderPagePooled(
                pageIndex, pixelWidth, pixelHeight, dark,
                () => IsStalePagedWorker(epoch, document),
                showAnnotations: showAnnots);
            stopwatch.Stop();
            return new RenderResult(pooled, stopwatch.Elapsed.TotalMilliseconds);
        });

        using PooledPageBitmap? rendered = result.Bitmap;
        if (rendered is null || IsStalePaged(epoch, document))
            return (null, 0);

        _renderTimes.Add(result.Milliseconds);
        return (BitmapFactory.CreateWriteableBitmap(rendered), rendered.ByteLength);
    }

    private bool IsStalePaged(int epoch, PdfiumDocument document)
        => epoch != _pagedEpoch || !ReferenceEquals(document, _document) || IsContinuousActive;

    private bool IsStalePagedWorker(int epoch, PdfiumDocument document)
        => epoch != Volatile.Read(ref _pagedEpoch)
           || !ReferenceEquals(document, Volatile.Read(ref _document))
           || IsContinuousMode(_viewMode);

    // ---------------------------------------------------------------------
    // High-zoom viewport RenderTile crisp detail overlay
    // ---------------------------------------------------------------------

    private void ScheduleDetailTileRefresh()
    {
        if (_document is null || _zoomDebounceTimer?.IsRunning == true || _isOpticalPinchActive)
            return;
        _tileEpoch++;
        _detailTileTimer?.Stop();
        _detailTileTimer?.Start();
    }

    private async void DetailTileTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        await RefreshDetailTilesAsync();
    }

    private async Task RefreshDetailTilesAsync()
    {
        if (_document is null || _zoomDebounceTimer?.IsRunning == true || _isOpticalPinchActive)
            return;

        PdfiumDocument document = _document;
        int epoch = _tileEpoch;
        bool invert = _invertPageColors;
        bool showAnnots = _showAnnotationsOnPage;
        ScrollViewer scroller = IsContinuousActive ? ContinuousScroller : PagedScroller;
        double vw = scroller.ViewportWidth;
        double vh = scroller.ViewportHeight;
        if (vw < 10 || vh < 10) return;

        var visibleIndices = new HashSet<int>();
        var requests = new List<(PdfPageVm Vm, int VirtualW, int VirtualH, int TileX, int TileY, int TileW, int TileH)>();

        foreach (PdfPageSurface surface in _activeSurfaces.ToArray())
        {
            PdfPageVm? vm = surface.PageVm;
            if (vm is null || surface.ActualWidth < 2 || surface.ActualHeight < 2)
                continue;

            visibleIndices.Add(vm.PageIndex);
            double desiredW = vm.Width * _rasterScale;
            double desiredH = vm.Height * _rasterScale;
            if (desiredW <= vm.PixelWidth * 1.08 && desiredH <= vm.PixelHeight * 1.08)
            {
                vm.ClearTile();
                continue;
            }

            Rect pageRectInScroller;
            try
            {
                pageRectInScroller = surface.TransformToVisual(scroller)
                    .TransformBounds(new Rect(0, 0, surface.ActualWidth, surface.ActualHeight));
            }
            catch
            {
                continue;
            }

            const double padDip = 64;
            double visLeft = Math.Max(0, -padDip - pageRectInScroller.X);
            double visTop = Math.Max(0, -padDip - pageRectInScroller.Y);
            double visRight = Math.Min(surface.ActualWidth, vw + padDip - pageRectInScroller.X);
            double visBottom = Math.Min(surface.ActualHeight, vh + padDip - pageRectInScroller.Y);
            if (visRight <= visLeft || visBottom <= visTop)
            {
                vm.ClearTile();
                continue;
            }

            double clampedVirtualW = Math.Min(32768.0, desiredW);
            double clampedVirtualH = Math.Min(32768.0, desiredH);
            double normW = (visRight - visLeft) / Math.Max(1, surface.ActualWidth);
            double normH = (visBottom - visTop) / Math.Max(1, surface.ActualHeight);

            // Guarantee tile texture stays <= 4096x4096 while preserving aspect ratio
            if (normW * clampedVirtualW > 4096.0)
            {
                double s = 4096.0 / Math.Max(1.0, normW * clampedVirtualW);
                clampedVirtualW *= s;
                clampedVirtualH *= s;
            }
            if (normH * clampedVirtualH > 4096.0)
            {
                double s = 4096.0 / Math.Max(1.0, normH * clampedVirtualH);
                clampedVirtualW *= s;
                clampedVirtualH *= s;
            }

            int virtualPxW = Math.Max(1, (int)Math.Round(clampedVirtualW));
            int virtualPxH = Math.Max(1, (int)Math.Round(clampedVirtualH));
            if (virtualPxW <= vm.PixelWidth * 1.08 && virtualPxH <= vm.PixelHeight * 1.08)
            {
                vm.ClearTile();
                continue;
            }

            int tileX = Math.Clamp((int)Math.Floor(visLeft / surface.ActualWidth * virtualPxW), 0, Math.Max(0, virtualPxW - 1));
            int tileY = Math.Clamp((int)Math.Floor(visTop / surface.ActualHeight * virtualPxH), 0, Math.Max(0, virtualPxH - 1));
            int tileRight = Math.Clamp((int)Math.Ceiling(visRight / surface.ActualWidth * virtualPxW), tileX + 1, virtualPxW);
            int tileBottom = Math.Clamp((int)Math.Ceiling(visBottom / surface.ActualHeight * virtualPxH), tileY + 1, virtualPxH);
            int tileW = tileRight - tileX;
            int tileH = tileBottom - tileY;

            // Check strict non-padded viewport against existing overscan tile so tiny pans stay cached
            double strictLeft = Math.Max(0, -pageRectInScroller.X);
            double strictTop = Math.Max(0, -pageRectInScroller.Y);
            double strictRight = Math.Min(surface.ActualWidth, vw - pageRectInScroller.X);
            double strictBottom = Math.Min(surface.ActualHeight, vh - pageRectInScroller.Y);
            if (strictRight > strictLeft && strictBottom > strictTop)
            {
                int reqX = Math.Clamp((int)Math.Floor(strictLeft / surface.ActualWidth * virtualPxW), 0, Math.Max(0, virtualPxW - 1));
                int reqY = Math.Clamp((int)Math.Floor(strictTop / surface.ActualHeight * virtualPxH), 0, Math.Max(0, virtualPxH - 1));
                int reqR = Math.Clamp((int)Math.Ceiling(strictRight / surface.ActualWidth * virtualPxW), reqX + 1, virtualPxW);
                int reqB = Math.Clamp((int)Math.Ceiling(strictBottom / surface.ActualHeight * virtualPxH), reqY + 1, virtualPxH);
                if (vm.CoversViewportTile(virtualPxW, virtualPxH, reqX, reqY, reqR - reqX, reqB - reqY))
                    continue;
            }

            requests.Add((vm, virtualPxW, virtualPxH, tileX, tileY, tileW, tileH));
        }

        foreach (int readyIdx in _readyPageBytes.Keys.ToArray())
        {
            if (!visibleIndices.Contains(readyIdx) && readyIdx >= 0 && readyIdx < _pages.Count)
                _pages[readyIdx].ClearTile();
        }

        foreach (var req in requests)
        {
            if (epoch != _tileEpoch || !ReferenceEquals(document, _document))
                return;

            PooledPageBitmap? pooled = null;
            try
            {
                pooled = await Task.Run(() => document.TryRenderTilePooled(
                    req.Vm.PageIndex, req.VirtualW, req.VirtualH,
                    req.TileX, req.TileY, req.TileW, req.TileH,
                    invert,
                    () => epoch != Volatile.Read(ref _tileEpoch) || !ReferenceEquals(document, Volatile.Read(ref _document)),
                    showAnnotations: showAnnots));
                if (pooled is null || epoch != _tileEpoch || !ReferenceEquals(document, _document))
                    continue;

                WriteableBitmap tileBmp = BitmapFactory.CreateWriteableBitmap(pooled);
                double dipLeft = (double)req.TileX / req.VirtualW * req.Vm.Width;
                double dipTop = (double)req.TileY / req.VirtualH * req.Vm.Height;
                double dipW = (double)req.TileW / req.VirtualW * req.Vm.Width;
                double dipH = (double)req.TileH / req.VirtualH * req.Vm.Height;
                req.Vm.SetTile(tileBmp, dipLeft, dipTop, dipW, dipH,
                    req.VirtualW, req.VirtualH, req.TileX, req.TileY, req.TileW, req.TileH);
            }
            catch
            {
                // Keep stretched base bitmap cleanly if high-zoom tile fails.
            }
            finally
            {
                pooled?.Dispose();
            }
        }
    }

    // ---------------------------------------------------------------------
    // Lazy interactive metadata cache, text selection, /Link, /Contents
    // ---------------------------------------------------------------------

    private async Task<PdfPageInteractiveData?> EnsureInteractiveDataAsync(int pageIndex)
    {
        if (_document is null || pageIndex < 0 || pageIndex >= _pages.Count)
            return null;

        PdfPageVm vm = _pages[pageIndex];
        if (vm.InteractiveData is not null)
            return vm.InteractiveData;

        if (!_interactiveLoading.Add(pageIndex))
            return null;

        PdfiumDocument document = _document;
        int epoch = _interactiveEpoch;
        try
        {
            PdfPageInteractiveData data = await Task.Run(() => document.GetPageInteractiveData(pageIndex));
            if (epoch != _interactiveEpoch || !ReferenceEquals(document, _document) || pageIndex >= _pages.Count)
                return null;

            vm.SetInteractiveData(data);
            _interactiveCacheOrder.Enqueue(pageIndex);
            TrimInteractiveCache();
            return data;
        }
        catch
        {
            return null;
        }
        finally
        {
            _interactiveLoading.Remove(pageIndex);
        }
    }

    private void TrimInteractiveCache()
    {
        while (_interactiveCacheOrder.Count > MaxCachedInteractivePages)
        {
            int candidate = _interactiveCacheOrder.Dequeue();
            if (candidate < 0 || candidate >= _pages.Count) continue;
            if (IsContinuousActive && candidate >= _visibleFirst && candidate <= _visibleLast)
            {
                _interactiveCacheOrder.Enqueue(candidate);
                if (_interactiveCacheOrder.Count <= MaxCachedInteractivePages + 8)
                    return;
                continue;
            }
            if (_selectedRanges.Any(r => r.PageIndex == candidate))
                continue;
            _pages[candidate].SetInteractiveData(null);
        }
    }

    public void RegisterSurface(PdfPageSurface surface) => _activeSurfaces.Add(surface);

    public void UnregisterSurface(PdfPageSurface surface)
    {
        _activeSurfaces.Remove(surface);
        if (ReferenceEquals(_capturedSurface, surface))
        {
            _capturedSurface = null;
            _isPointerPressedOnPage = false;
            _isDraggingSelection = false;
        }
    }

    private static (double NormX, double NormY) ToNormalizedPoint(PdfPageSurface surface, Point pt)
    {
        double w = Math.Max(1.0, surface.ActualWidth);
        double h = Math.Max(1.0, surface.ActualHeight);
        return (Math.Clamp(pt.X / w, 0.0, 1.0), Math.Clamp(pt.Y / h, 0.0, 1.0));
    }

    public void OnSurfacePointerPressed(PdfPageSurface surface, PointerRoutedEventArgs e)
    {
        if (_document is null || surface.PageVm is not PdfPageVm vm) return;

        PointerPoint stagePt = e.GetCurrentPoint(Stage);
        if (!stagePt.Properties.IsLeftButtonPressed) return;

        Point localPt = e.GetCurrentPoint(surface).Position;
        (double normX, double normY) = ToNormalizedPoint(surface, localPt);

        _pointerDownRootPoint = e.GetCurrentPoint(RootGrid).Position;
        _isPointerPressedOnPage = true;
        _isDraggingSelection = false;
        _pendingClickLink = null;
        _pendingClickAnnotation = null;
        _selectionAnchor = (-1, -1);
        _selectionFocus = (-1, -1);

        PdfPageInteractiveData? data = vm.InteractiveData;
        if (data is null)
        {
            _ = EnsureInteractiveDataAsync(vm.PageIndex);
            return;
        }

        if (_annotToolMode is AnnotationToolMode.PlaceSingleSticky or AnnotationToolMode.PlaceContinuousSticky)
        {
            FocusReaderStage();
            e.Handled = true;
            return;
        }

        _pendingClickLink = data.HitTestLink(normX, normY);
        if (_pendingClickLink is null && _showAnnotationsOnPage)
            _pendingClickAnnotation = data.HitTestAnnotation(normX, normY);

        int charIdx = _pendingClickLink is null
            ? data.HitTestCharIndex(normX, normY, snapForDrag: false)
            : -1;
        if (charIdx >= 0)
        {
            _selectionAnchor = (vm.PageIndex, charIdx);
            _selectionFocus = _selectionAnchor;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && surface.CapturePointer(e.Pointer))
            _capturedSurface = surface;

        FocusReaderStage();
        e.Handled = true;
    }

    public void OnSurfacePointerMoved(PdfPageSurface surface, PointerRoutedEventArgs e)
    {
        if (_document is null || surface.PageVm is not PdfPageVm vm) return;

        if (_isPointerPressedOnPage && _selectionAnchor.PageIndex >= 0)
        {
            Point rootPt = e.GetCurrentPoint(RootGrid).Position;
            double dx = rootPt.X - _pointerDownRootPoint.X;
            double dy = rootPt.Y - _pointerDownRootPoint.Y;
            if (!_isDraggingSelection && (dx * dx + dy * dy) > 16.0)
            {
                _isDraggingSelection = true;
                _pendingClickLink = null;
                _pendingClickAnnotation = null;
                surface.SetCursor(InputSystemCursorShape.IBeam);
                surface.SetHoverTip(null);
            }

            if (_isDraggingSelection)
            {
                (PdfPageSurface? targetSurface, double targetNormX, double targetNormY) =
                    ResolveTargetSurfaceForRootPoint(rootPt, surface);
                if (targetSurface?.PageVm is PdfPageVm targetVm)
                {
                    if (targetVm.InteractiveData is PdfPageInteractiveData targetData)
                    {
                        int hitChar = targetData.HitTestCharIndex(targetNormX, targetNormY, snapForDrag: true);
                        if (hitChar >= 0)
                        {
                            _selectionFocus = (targetVm.PageIndex, hitChar);
                            ApplyTextSelectionRange(
                                _selectionAnchor.PageIndex, _selectionAnchor.CharIndex,
                                _selectionFocus.PageIndex, _selectionFocus.CharIndex);
                        }
                    }
                    else
                    {
                        _ = EnsureInteractiveDataAsync(targetVm.PageIndex);
                    }
                }
            }
            return;
        }

        PdfPageInteractiveData? hoverData = vm.InteractiveData;
        if (hoverData is null)
        {
            surface.SetCursor(InputSystemCursorShape.Arrow);
            surface.SetHoverTip(null);
            _ = EnsureInteractiveDataAsync(vm.PageIndex);
            return;
        }

        Point localPt = e.GetCurrentPoint(surface).Position;
        (double normX, double normY) = ToNormalizedPoint(surface, localPt);

        PdfPageLink? link = hoverData.HitTestLink(normX, normY);
        if (link is not null && _annotToolMode is not (AnnotationToolMode.PlaceSingleSticky or AnnotationToolMode.PlaceContinuousSticky))
        {
            surface.SetCursor(InputSystemCursorShape.Hand);
            string tip = link.Kind == PdfLinkKind.Internal
                ? $"跳转至第 {link.TargetPageIndex + 1} 页"
                : $"打开链接：{link.Uri}";
            surface.SetHoverTip(tip);
            return;
        }

        PdfPageAnnotation? annot = _showAnnotationsOnPage ? hoverData.HitTestAnnotation(normX, normY) : null;
        if (annot is not null)
        {
            surface.SetCursor(InputSystemCursorShape.Hand);
            if (!string.IsNullOrWhiteSpace(annot.Contents))
            {
                string preview = annot.Contents.Length > 72
                    ? annot.Contents[..72] + "…"
                    : annot.Contents;
                surface.SetHoverTip($"{annot.SubtypeLabel}：{preview}（点击查看或编辑）");
            }
            else
            {
                surface.SetHoverTip($"{annot.SubtypeLabel}（点击添加笔记、修改颜色或删除）");
            }
            return;
        }

        if (_annotToolMode is AnnotationToolMode.PlaceSingleSticky or AnnotationToolMode.PlaceContinuousSticky)
        {
            surface.SetCursor(InputSystemCursorShape.Cross);
            surface.SetHoverTip("点击页面放置便签批注（Esc 退出）");
            return;
        }

        int hoveredChar = hoverData.HitTestCharIndex(normX, normY, snapForDrag: false);
        surface.SetCursor(hoveredChar >= 0 ? InputSystemCursorShape.IBeam : InputSystemCursorShape.Arrow);
        surface.SetHoverTip(null);
    }

    public async void OnSurfacePointerReleased(PdfPageSurface surface, PointerRoutedEventArgs e)
    {
        bool wasDragging = _isDraggingSelection;
        PdfPageLink? link = _pendingClickLink;
        PdfPageAnnotation? annot = _pendingClickAnnotation;
        Point releasePt = e.GetCurrentPoint(surface).Position;
        (double normX, double normY) = ToNormalizedPoint(surface, releasePt);
        int pageIndex = surface.PageVm?.PageIndex ?? -1;

        ReleaseSurfacePointerCapture(e.Pointer);

        if (_document is null)
            return;

        if (wasDragging)
        {
            if (_selectedRanges.Count > 0 &&
                _annotToolMode is AnnotationToolMode.AutoHighlight or AnnotationToolMode.AutoUnderline or AnnotationToolMode.AutoStrikeOut)
            {
                int subtype = _annotToolMode switch
                {
                    AnnotationToolMode.AutoUnderline => PdfAnnotationSubtypes.Underline,
                    AnnotationToolMode.AutoStrikeOut => PdfAnnotationSubtypes.StrikeOut,
                    _ => PdfAnnotationSubtypes.Highlight
                };
                try { await ApplySelectionMarkupAsync(subtype); }
                catch (Exception ex) { ShowError("添加批注失败", ex.Message); }
            }
            return;
        }

        if (pageIndex >= 0 &&
            _annotToolMode is AnnotationToolMode.PlaceSingleSticky or AnnotationToolMode.PlaceContinuousSticky)
        {
            if (annot is not null)
            {
                ShowAnnotationFlyout(surface, releasePt, annot, focusEditor: true);
                return;
            }

            if (_annotToolMode == AnnotationToolMode.PlaceSingleSticky)
                SetAnnotationToolMode(AnnotationToolMode.None);

            try { await CreateStickyNoteAtAsync(surface, pageIndex, normX, normY); }
            catch (Exception ex) { ShowError("添加便签批注失败", ex.Message); }
            return;
        }

        if (link is not null)
        {
            ClearTextSelection();
            if (link.Kind == PdfLinkKind.Internal && link.TargetPageIndex >= 0)
            {
                try { await NavigateWithHistoryAsync(link.TargetPageIndex, link.TargetNormalizedTop, animate: false); }
                catch (Exception ex) { ShowError("无法跳转链接", ex.Message); }
            }
            else if (link.Kind == PdfLinkKind.ExternalUri &&
                     Uri.TryCreate(link.Uri, UriKind.Absolute, out Uri? uri))
            {
                try { _ = await Windows.System.Launcher.LaunchUriAsync(uri); }
                catch (Exception ex) { ShowError("无法打开外部链接", ex.Message); }
            }
            return;
        }

        if (annot is not null)
        {
            ShowAnnotationFlyout(surface, releasePt, annot);
            return;
        }

        ClearTextSelection();
    }

    public async void OnSurfaceRightTapped(PdfPageSurface surface, RightTappedRoutedEventArgs e)
    {
        if (_document is null || surface.PageVm is not PdfPageVm vm) return;

        Point localPt = e.GetPosition(surface);
        (double normX, double normY) = ToNormalizedPoint(surface, localPt);
        PdfPageInteractiveData? data = vm.InteractiveData ?? await EnsureInteractiveDataAsync(vm.PageIndex);
        PdfPageAnnotation? hitAnnot = _showAnnotationsOnPage ? data?.HitTestAnnotation(normX, normY) : null;

        var flyout = new MenuFlyout();
        bool isAppleStandard = _menuBarStandard == MenuBarStandard.Apple;

        if (_selectedRanges.Count > 0)
        {
            var copyItem = new MenuFlyoutItem { Text = "复制选中文本", Icon = new FontIcon { Glyph = "\uE8C8" }, KeyboardAcceleratorTextOverride = "Ctrl+C" };
            copyItem.Click += async (_, _) =>
            {
                try { await CopySelectionToClipboardAsync(); }
                catch (Exception ex) { ShowError("复制失败", ex.Message); }
            };

            var findSelItem = new MenuFlyoutItem { Text = "查找所选内容", Icon = new FontIcon { Glyph = "\uE721" }, KeyboardAcceleratorTextOverride = "Ctrl+E" };
            findSelItem.Click += async (_, _) =>
            {
                try { await UseSelectionForFindAsync(); }
                catch (Exception ex) { ShowError("无法查找所选内容", ex.Message); }
            };

            var hlItem = new MenuFlyoutItem { Text = "高亮选中文本", Icon = new FontIcon { Glyph = "\uE7E6" }, KeyboardAcceleratorTextOverride = "Ctrl+Shift+H" };
            hlItem.Click += async (_, _) =>
            {
                try { await ApplySelectionMarkupAsync(PdfAnnotationSubtypes.Highlight); }
                catch (Exception ex) { ShowError("添加高亮失败", ex.Message); }
            };

            var hlNoteItem = new MenuFlyoutItem { Text = "高亮并添加笔记…", Icon = new FontIcon { Glyph = "\uE70F" }, KeyboardAcceleratorTextOverride = "Ctrl+Alt+N" };
            hlNoteItem.Click += async (_, _) =>
            {
                try { await ApplySelectionMarkupAsync(PdfAnnotationSubtypes.Highlight, openNoteEditorAfter: true); }
                catch (Exception ex) { ShowError("添加批注失败", ex.Message); }
            };

            var ulItem = new MenuFlyoutItem { Text = "下划线选中文本", Icon = new FontIcon { Glyph = "\uE8DC" }, KeyboardAcceleratorTextOverride = "Ctrl+Shift+U" };
            ulItem.Click += async (_, _) =>
            {
                try { await ApplySelectionMarkupAsync(PdfAnnotationSubtypes.Underline); }
                catch (Exception ex) { ShowError("添加下划线失败", ex.Message); }
            };

            var stItem = new MenuFlyoutItem { Text = "删除线选中文本", Icon = new FontIcon { Glyph = "\uEDE0" }, KeyboardAcceleratorTextOverride = "Ctrl+Shift+K" };
            stItem.Click += async (_, _) =>
            {
                try { await ApplySelectionMarkupAsync(PdfAnnotationSubtypes.StrikeOut); }
                catch (Exception ex) { ShowError("添加删除线失败", ex.Message); }
            };

            flyout.Items.Add(copyItem);
            flyout.Items.Add(findSelItem);
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(hlItem);
            flyout.Items.Add(hlNoteItem);
            flyout.Items.Add(ulItem);
            flyout.Items.Add(stItem);
            flyout.Items.Add(BuildColorSubMenu());
        }
        else if (hitAnnot is not null)
        {
            var editItem = new MenuFlyoutItem { Text = "编辑笔记 / 更改颜色…", Icon = new FontIcon { Glyph = "\uE70F" } };
            editItem.Click += (_, _) => ShowAnnotationFlyout(surface, localPt, hitAnnot, focusEditor: true);

            var locateSidebarItem = new MenuFlyoutItem
            {
                Text = isAppleStandard ? "在“高亮与笔记”中显示" : "在导航窗格中显示",
                Icon = new FontIcon { Glyph = "\uE90C" }
            };
            locateSidebarItem.Click += (_, _) =>
            {
                SetSidebarVisible(true);
                SetSidebarTab(SidebarTab.Annotations, fromUser: true);
            };

            flyout.Items.Add(editItem);
            flyout.Items.Add(locateSidebarItem);

            if (!string.IsNullOrWhiteSpace(hitAnnot.DisplayText))
            {
                var copyAnnotItem = new MenuFlyoutItem { Text = "复制批注内容", Icon = new FontIcon { Glyph = "\uE8C8" } };
                copyAnnotItem.Click += (_, _) => CopyPlainTextToClipboard(hitAnnot.DisplayText);
                flyout.Items.Add(copyAnnotItem);
            }

            flyout.Items.Add(new MenuFlyoutSeparator());
            var deleteItem = new MenuFlyoutItem { Text = "删除此批注", Icon = new FontIcon { Glyph = "\uE74D" } };
            deleteItem.Click += async (_, _) =>
            {
                try { await DeleteAnnotationAsync(hitAnnot); }
                catch (Exception ex) { ShowError("删除批注失败", ex.Message); }
            };
            flyout.Items.Add(deleteItem);
        }
        else
        {
            var addNoteHere = new MenuFlyoutItem { Text = "在此处添加便签批注…", Icon = new FontIcon { Glyph = "\uE70B" } };
            addNoteHere.Click += async (_, _) =>
            {
                try { await CreateStickyNoteAtAsync(surface, vm.PageIndex, normX, normY); }
                catch (Exception ex) { ShowError("添加便签批注失败", ex.Message); }
            };

            var selectAllItem = new MenuFlyoutItem { Text = "全选本页文本", Icon = new FontIcon { Glyph = "\uE8B3" }, KeyboardAcceleratorTextOverride = "Ctrl+A" };
            selectAllItem.Click += async (_, _) =>
            {
                try { await SelectAllOnCurrentPageAsync(); }
                catch (Exception ex) { ShowError("全选失败", ex.Message); }
            };

            var toggleShowItem = new ToggleMenuFlyoutItem
            {
                Text = "在页面上显示批注",
                IsChecked = _showAnnotationsOnPage,
                KeyboardAcceleratorTextOverride = "Ctrl+Alt+A"
            };
            toggleShowItem.Click += async (_, _) =>
            {
                try { await SetShowAnnotationsOnPageAsync(!_showAnnotationsOnPage); }
                catch (Exception ex) { ShowError("无法切换批注显示", ex.Message); }
            };

            var showListItem = new MenuFlyoutItem
            {
                Text = isAppleStandard ? "打开高亮与笔记" : "打开批注窗格",
                Icon = new FontIcon { Glyph = "\uE90C" },
                KeyboardAcceleratorTextOverride = "Ctrl+Alt+4"
            };
            showListItem.Click += (_, _) => ActivateOrToggleSidebarTab(SidebarTab.Annotations);

            flyout.Items.Add(addNoteHere);
            flyout.Items.Add(BuildColorSubMenu());
            if (_annotUndoStack.Count > 0)
            {
                var undoCtxItem = new MenuFlyoutItem
                {
                    Text = $"撤销{_annotUndoStack[^1].Label}",
                    Icon = new FontIcon { Glyph = "\uE7A7" },
                    KeyboardAcceleratorTextOverride = "Ctrl+Z"
                };
                undoCtxItem.Click += async (_, _) =>
                {
                    try { await UndoAnnotationAsync(); }
                    catch (Exception ex) { ShowError("撤销批注失败", ex.Message); }
                };
                flyout.Items.Add(new MenuFlyoutSeparator());
                flyout.Items.Add(undoCtxItem);
            }
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(selectAllItem);
            flyout.Items.Add(toggleShowItem);
            flyout.Items.Add(showListItem);
        }

        AttachMenuAcceleratorHints(flyout.Items);
        e.Handled = true;
        flyout.ShowAt(surface, new FlyoutShowOptions { Position = localPt });

        MenuFlyoutSubItem BuildColorSubMenu()
        {
            var sub = new MenuFlyoutSubItem { Text = "批注颜色", Icon = new FontIcon { Glyph = "\uE790" } };
            foreach (AnnotationColorPreset preset in Enum.GetValues<AnnotationColorPreset>())
            {
                MenuFlyoutItem ci = isAppleStandard
                    ? new ToggleMenuFlyoutItem
                    {
                        Text = GetPresetDisplayName(preset),
                        IsChecked = _annotColorPreset == preset
                    }
                    : new RadioMenuFlyoutItem
                    {
                        Text = GetPresetDisplayName(preset),
                        GroupName = $"{_radioScope}.CtxAnnotColor",
                        IsChecked = _annotColorPreset == preset
                    };
                AnnotationColorPreset captured = preset;
                ci.Click += (_, _) =>
                {
                    _annotColorPreset = captured;
                    UpdateAnnotationMenuChrome();
                };
                sub.Items.Add(ci);
            }
            return sub;
        }
    }

    public void OnSurfacePointerCaptureLost(PdfPageSurface surface, PointerRoutedEventArgs e)
    {
        ReleaseSurfacePointerCapture(e.Pointer);
    }

    public void OnSurfacePointerExited(PdfPageSurface surface)
    {
        if (!_isDraggingSelection)
        {
            surface.SetCursor(InputSystemCursorShape.Arrow);
            surface.SetHoverTip(null);
        }
    }

    public void OnSurfaceDoubleTapped(PdfPageSurface surface, DoubleTappedRoutedEventArgs e)
    {
        if (_document is null || surface.PageVm is not PdfPageVm vm) return;
        PdfPageInteractiveData? data = vm.InteractiveData;
        if (data is null) return;

        Point localPt = e.GetPosition(surface);
        (double normX, double normY) = ToNormalizedPoint(surface, localPt);
        if (data.HitTestLink(normX, normY) is not null) return;

        int charIdx = data.HitTestCharIndex(normX, normY, snapForDrag: false);
        if (charIdx < 0) return;

        (int start, int end) = data.GetWordRangeAt(charIdx);
        if (end >= start)
        {
            _selectionAnchor = (vm.PageIndex, start);
            _selectionFocus = (vm.PageIndex, end);
            ApplyTextSelectionRange(vm.PageIndex, start, vm.PageIndex, end);
            e.Handled = true;
        }
    }

    private void ReleaseSurfacePointerCapture(Pointer? pointer)
    {
        if (_capturedSurface is not null)
        {
            if (pointer is not null)
            {
                try { _capturedSurface.ReleasePointerCapture(pointer); }
                catch { }
            }
            _capturedSurface = null;
        }
        _isPointerPressedOnPage = false;
        _isDraggingSelection = false;
        _pendingClickLink = null;
        _pendingClickAnnotation = null;
    }

    private (PdfPageSurface? Surface, double NormX, double NormY) ResolveTargetSurfaceForRootPoint(
        Point rootPt, PdfPageSurface fallback)
    {
        PdfPageSurface? bestSurface = fallback;
        double bestDist = double.MaxValue;
        Rect bestBounds = default;

        foreach (PdfPageSurface candidate in _activeSurfaces)
        {
            if (candidate.PageVm is null || candidate.ActualWidth < 2 || candidate.ActualHeight < 2)
                continue;
            Rect bounds;
            try
            {
                bounds = candidate.TransformToVisual(RootGrid)
                    .TransformBounds(new Rect(0, 0, candidate.ActualWidth, candidate.ActualHeight));
            }
            catch
            {
                continue;
            }

            if (bounds.Contains(rootPt))
            {
                double nx = Math.Clamp((rootPt.X - bounds.X) / bounds.Width, 0, 1);
                double ny = Math.Clamp((rootPt.Y - bounds.Y) / bounds.Height, 0, 1);
                return (candidate, nx, ny);
            }

            double dx = rootPt.X < bounds.Left ? bounds.Left - rootPt.X : (rootPt.X > bounds.Right ? rootPt.X - bounds.Right : 0);
            double dy = rootPt.Y < bounds.Top ? bounds.Top - rootPt.Y : (rootPt.Y > bounds.Bottom ? rootPt.Y - bounds.Bottom : 0);
            double dist = dy * 2.0 + dx;
            if (dist < bestDist)
            {
                bestDist = dist;
                bestSurface = candidate;
                bestBounds = bounds;
            }
        }

        if (bestSurface is null || bestBounds.Width <= 0 || bestBounds.Height <= 0)
        {
            Point local = default;
            try
            {
                Rect fb = fallback.TransformToVisual(RootGrid)
                    .TransformBounds(new Rect(0, 0, fallback.ActualWidth, fallback.ActualHeight));
                local = new Point(
                    Math.Clamp((rootPt.X - fb.X) / Math.Max(1, fb.Width), 0, 1),
                    Math.Clamp((rootPt.Y - fb.Y) / Math.Max(1, fb.Height), 0, 1));
            }
            catch { }
            return (fallback, local.X, local.Y);
        }

        return (bestSurface,
            Math.Clamp((rootPt.X - bestBounds.X) / bestBounds.Width, 0, 1),
            Math.Clamp((rootPt.Y - bestBounds.Y) / bestBounds.Height, 0, 1));
    }

    private void ClearTextSelection()
    {
        foreach (var range in _selectedRanges)
        {
            if (range.PageIndex >= 0 && range.PageIndex < _pages.Count)
                _pages[range.PageIndex].SetSelectionRects(Array.Empty<PdfNormalizedRect>());
        }
        _selectedRanges.Clear();
        UpdateEditAndSearchMenuChrome();
    }

    private void ApplyTextSelectionRange(int anchorPage, int anchorChar, int focusPage, int focusChar)
    {
        if (anchorPage < 0 || focusPage < 0 || anchorPage >= _pages.Count || focusPage >= _pages.Count)
            return;

        bool reverse = focusPage < anchorPage || (focusPage == anchorPage && focusChar < anchorChar);
        int startPage = reverse ? focusPage : anchorPage;
        int startChar = reverse ? focusChar : anchorChar;
        int endPage = reverse ? anchorPage : focusPage;
        int endChar = reverse ? anchorChar : focusChar;

        foreach (var old in _selectedRanges)
        {
            if ((old.PageIndex < startPage || old.PageIndex > endPage) &&
                old.PageIndex >= 0 && old.PageIndex < _pages.Count)
            {
                _pages[old.PageIndex].SetSelectionRects(Array.Empty<PdfNormalizedRect>());
            }
        }
        _selectedRanges.Clear();

        for (int p = startPage; p <= endPage; p++)
        {
            PdfPageInteractiveData? data = _pages[p].InteractiveData;
            if (data is null)
            {
                _ = EnsureInteractiveDataAsync(p);
                continue;
            }
            if (data.CharCount == 0)
            {
                _pages[p].SetSelectionRects(Array.Empty<PdfNormalizedRect>());
                continue;
            }

            int pageStart = p == startPage ? Math.Clamp(startChar, 0, data.CharCount - 1) : 0;
            int pageEnd = p == endPage ? Math.Clamp(endChar, 0, data.CharCount - 1) : data.CharCount - 1;
            if (pageEnd < pageStart) (pageStart, pageEnd) = (pageEnd, pageStart);

            _selectedRanges.Add((p, pageStart, pageEnd));
            _pages[p].SetSelectionRects(data.GetSelectionRects(pageStart, pageEnd));
        }
        UpdateEditAndSearchMenuChrome();
    }

    private async Task SelectAllOnCurrentPageAsync()
    {
        if (_document is null || _pages.Count == 0) return;
        int pageIndex = Math.Clamp(_currentPage, 0, _pages.Count - 1);
        PdfPageInteractiveData? data = await EnsureInteractiveDataAsync(pageIndex);
        if (data is null || data.CharCount == 0) return;

        _selectionAnchor = (pageIndex, 0);
        _selectionFocus = (pageIndex, data.CharCount - 1);
        ApplyTextSelectionRange(pageIndex, 0, pageIndex, data.CharCount - 1);
    }

    private async Task<string> ExtractSelectedTextAsync()
    {
        if (_selectedRanges.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        foreach (var range in _selectedRanges)
        {
            if (range.PageIndex < 0 || range.PageIndex >= _pages.Count) continue;
            PdfPageInteractiveData? data = _pages[range.PageIndex].InteractiveData ??
                                           await EnsureInteractiveDataAsync(range.PageIndex);
            if (data is null) continue;
            string part = data.ExtractText(range.StartChar, range.EndChar);
            if (string.IsNullOrEmpty(part)) continue;
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(part);
        }

        return sb.ToString();
    }

    private async Task CopySelectionToClipboardAsync()
    {
        string text = await ExtractSelectedTextAsync();
        if (string.IsNullOrEmpty(text)) return;

        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
        try { Clipboard.Flush(); }
        catch { }
    }

    private void ShowAnnotationFlyout(PdfPageSurface surface, Point localPt, PdfPageAnnotation annot, bool focusEditor = false)
    {
        string headerText = string.IsNullOrEmpty(annot.Author)
            ? $"第 {annot.PageIndex + 1} 页 · {annot.SubtypeLabel}"
            : $"第 {annot.PageIndex + 1} 页 · {annot.SubtypeLabel} · {annot.Author}";

        var colorDot = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, annot.ColorR, annot.ColorG, annot.ColorB))
        };
        AutomationProperties.SetAccessibilityView(colorDot, AccessibilityView.Raw);

        var headerLabel = new TextBlock
        {
            Text = headerText,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var headerLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerLeft.Children.Add(colorDot);
        headerLeft.Children.Add(headerLabel);

        var swatchPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        var swatchVisuals = new List<(AnnotationColorPreset Preset, Button Button, Border Core, FontIcon Check)>();

        void UpdateSwatchSelectionVisuals(AnnotationColorPreset? activePreset)
        {
            foreach ((AnnotationColorPreset preset, Button button, Border core, FontIcon check) in swatchVisuals)
            {
                bool selected = activePreset == preset;
                string presetName = GetPresetDisplayName(preset);
                check.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
                core.BorderThickness = new Thickness(selected ? 2 : 1);
                button.BorderThickness = new Thickness(selected ? 1.5 : 1);
                AutomationProperties.SetName(button, selected
                    ? $"批注颜色：{presetName}（当前选中）"
                    : $"批注颜色：{presetName}");
            }
        }

        Flyout? flyout = null;
        var noteBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 76,
            MaxHeight = 170,
            PlaceholderText = "输入批注笔记内容… (Ctrl+Enter 保存)",
            Text = annot.Contents
        };
        AutomationProperties.SetName(noteBox, "批注笔记内容");

        (byte R, byte G, byte B)? chosenColor = null;
        foreach (AnnotationColorPreset preset in Enum.GetValues<AnnotationColorPreset>())
        {
            (byte pr, byte pg, byte pb) = GetPresetRgb(preset);
            var checkIcon = new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 11,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 20, 20, 22)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAccessibilityView(checkIcon, AccessibilityView.Raw);
            var swatchCore = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, pr, pg, pb)),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(160, 128, 128, 128)),
                Child = checkIcon
            };
            var swatchBtn = new Button
            {
                Width = 24,
                Height = 24,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(1),
                Content = swatchCore
            };
            swatchVisuals.Add((preset, swatchBtn, swatchCore, checkIcon));
            ToolTipService.SetToolTip(swatchBtn, GetPresetDisplayName(preset));
            AnnotationColorPreset capturedPreset = preset;
            swatchBtn.Click += async (_, _) =>
            {
                _annotColorPreset = capturedPreset;
                chosenColor = (pr, pg, pb);
                colorDot.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, pr, pg, pb));
                UpdateSwatchSelectionVisuals(capturedPreset);
                UpdateAnnotationMenuChrome();
                try
                {
                    await EditAnnotationAsync(annot, noteBox.Text, chosenColor);
                }
                catch (Exception ex)
                {
                    ShowError("更新批注颜色失败", ex.Message);
                }
            };
            swatchPanel.Children.Add(swatchBtn);
        }
        UpdateSwatchSelectionVisuals(MatchAnnotationColorPreset(annot.ColorR, annot.ColorG, annot.ColorB));

        var headerRow = new Grid();
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(headerLeft);
        Grid.SetColumn(swatchPanel, 1);
        headerRow.Children.Add(swatchPanel);

        var stack = new StackPanel
        {
            Width = 340,
            Spacing = 8,
            RequestedTheme = ActualTheme
        };
        stack.Children.Add(headerRow);

        if (!string.IsNullOrWhiteSpace(annot.QuotedText))
        {
            var quoteBorder = new Border
            {
                Style = (Style)Resources["AnnotationQuoteCardStyle"],
                BorderThickness = new Thickness(4, 0, 0, 0),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, annot.ColorR, annot.ColorG, annot.ColorB)),
                Child = new TextBlock
                {
                    Text = annot.QuotedText,
                    Style = (Style)Resources["InspectorKeyTextStyle"],
                    MaxLines = 3,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.Wrap
                }
            };
            stack.Children.Add(quoteBorder);
        }

        stack.Children.Add(noteBox);

        var deleteBtn = new Button { Content = "删除" };
        AutomationProperties.SetName(deleteBtn, "删除此批注");
        deleteBtn.Click += async (_, _) =>
        {
            flyout?.Hide();
            try { await DeleteAnnotationAsync(annot); }
            catch (Exception ex) { ShowError("删除批注失败", ex.Message); }
        };

        var copyBtn = new Button { Content = "复制" };
        AutomationProperties.SetName(copyBtn, "复制批注内容");
        copyBtn.Click += (_, _) =>
        {
            string toCopy = !string.IsNullOrWhiteSpace(noteBox.Text) ? noteBox.Text : annot.DisplayText;
            CopyPlainTextToClipboard(toCopy);
        };

        var saveBtn = new Button
        {
            Content = "保存笔记",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        AutomationProperties.SetName(saveBtn, "保存笔记");

        async Task CommitSaveAsync()
        {
            flyout?.Hide();
            try { await EditAnnotationAsync(annot, noteBox.Text, chosenColor); }
            catch (Exception ex) { ShowError("保存批注失败", ex.Message); }
        }

        saveBtn.Click += async (_, _) => await CommitSaveAsync();
        noteBox.PreviewKeyDown += async (_, keyArgs) =>
        {
            if (keyArgs.Key == VirtualKey.Enter && IsModifierDown(VirtualKey.Control))
            {
                keyArgs.Handled = true;
                await CommitSaveAsync();
            }
        };

        var rightButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        rightButtons.Children.Add(copyBtn);
        rightButtons.Children.Add(saveBtn);

        var footerRow = new Grid();
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerRow.Children.Add(deleteBtn);
        Grid.SetColumn(rightButtons, 1);
        footerRow.Children.Add(rightButtons);
        stack.Children.Add(footerRow);

        flyout = new Flyout
        {
            Content = stack,
            ShouldConstrainToRootBounds = true
        };
        _activeAnnotationFlyout?.Hide();
        _activeAnnotationFlyout = flyout;
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeAnnotationFlyout, flyout))
                _activeAnnotationFlyout = null;
            DispatcherQueue.TryEnqueue(EnsureReaderFocus);
        };
        if (focusEditor)
        {
            flyout.Opened += (_, _) =>
            {
                noteBox.Focus(FocusState.Programmatic);
                noteBox.SelectionStart = noteBox.Text.Length;
            };
        }
        flyout.ShowAt(surface, new FlyoutShowOptions
        {
            Position = localPt,
            Placement = FlyoutPlacementMode.Top
        });
    }

    // ---------------------------------------------------------------------
    // Annotations: create, edit, delete, show/hide, sidebar & save
    // ---------------------------------------------------------------------

    private static (byte R, byte G, byte B) GetPresetRgb(AnnotationColorPreset preset) => preset switch
    {
        AnnotationColorPreset.Green => (74, 222, 128),
        AnnotationColorPreset.Blue => (96, 165, 250),
        AnnotationColorPreset.Pink => (251, 113, 133),
        AnnotationColorPreset.Purple => (192, 132, 252),
        _ => (250, 204, 21)
    };

    private static AnnotationColorPreset? MatchAnnotationColorPreset(byte r, byte g, byte b)
    {
        AnnotationColorPreset? best = null;
        int bestDistance = int.MaxValue;
        foreach (AnnotationColorPreset preset in Enum.GetValues<AnnotationColorPreset>())
        {
            (byte pr, byte pg, byte pb) = GetPresetRgb(preset);
            int dr = r - pr, dg = g - pg, db = b - pb;
            if (Math.Abs(dr) > 28 || Math.Abs(dg) > 28 || Math.Abs(db) > 28)
                continue;
            int distance = dr * dr + dg * dg + db * db;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = preset;
            }
        }
        return best;
    }

    private static string GetPresetDisplayName(AnnotationColorPreset preset) => preset switch
    {
        AnnotationColorPreset.Green => "翡翠绿",
        AnnotationColorPreset.Blue => "天空蓝",
        AnnotationColorPreset.Pink => "珊瑚粉",
        AnnotationColorPreset.Purple => "薰衣草紫",
        _ => "琥珀黄（默认）"
    };

    private static void CopyPlainTextToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var pkg = new DataPackage();
        pkg.SetText(text);
        Clipboard.SetContent(pkg);
        try { Clipboard.Flush(); }
        catch { }
    }

    private void UpdateAnnotationMenuChrome()
    {
        bool hasDoc = _document is not null;
        bool canUndo = hasDoc && _annotUndoStack.Count > 0;
        bool canRedo = hasDoc && _annotRedoStack.Count > 0;
        string undoLabel = canUndo ? $"撤销{_annotUndoStack[^1].Label}" : "撤销批注";
        string redoLabel = canRedo ? $"重做{_annotRedoStack[^1].Label}" : "重做批注";

        MsMenuEditUndo.IsEnabled = canUndo;
        MsMenuEditUndo.Text = undoLabel;
        MsMenuEditRedo.IsEnabled = canRedo;
        MsMenuEditRedo.Text = redoLabel;

        AppleMenuEditUndo.IsEnabled = canUndo;
        AppleMenuEditUndo.Text = undoLabel;
        AppleMenuEditRedo.IsEnabled = canRedo;
        AppleMenuEditRedo.Text = redoLabel;

        MsMenuAnnotHighlight.IsEnabled = hasDoc;
        MsMenuAnnotUnderline.IsEnabled = hasDoc;
        MsMenuAnnotStrikeOut.IsEnabled = hasDoc;
        MsMenuAnnotHighlightWithNote.IsEnabled = hasDoc;

        AppleMenuAnnotHighlight.IsEnabled = hasDoc;
        AppleMenuAnnotUnderline.IsEnabled = hasDoc;
        AppleMenuAnnotStrikeOut.IsEnabled = hasDoc;
        AppleMenuAnnotHighlightWithNote.IsEnabled = hasDoc;
        AppleMenuAnnotPlaceNote.IsEnabled = hasDoc;

        bool isYellow = _annotColorPreset == AnnotationColorPreset.Yellow;
        bool isGreen = _annotColorPreset == AnnotationColorPreset.Green;
        bool isBlue = _annotColorPreset == AnnotationColorPreset.Blue;
        bool isPink = _annotColorPreset == AnnotationColorPreset.Pink;
        bool isPurple = _annotColorPreset == AnnotationColorPreset.Purple;

        MsMenuAnnotColorYellow.IsChecked = isYellow;
        MsMenuAnnotColorGreen.IsChecked = isGreen;
        MsMenuAnnotColorBlue.IsChecked = isBlue;
        MsMenuAnnotColorPink.IsChecked = isPink;
        MsMenuAnnotColorPurple.IsChecked = isPurple;

        AppleMenuAnnotColorYellow.IsChecked = isYellow;
        AppleMenuAnnotColorGreen.IsChecked = isGreen;
        AppleMenuAnnotColorBlue.IsChecked = isBlue;
        AppleMenuAnnotColorPink.IsChecked = isPink;
        AppleMenuAnnotColorPurple.IsChecked = isPurple;

        bool isToolNone = _annotToolMode == AnnotationToolMode.None;
        bool isToolHighlight = _annotToolMode == AnnotationToolMode.AutoHighlight;
        bool isToolUnderline = _annotToolMode == AnnotationToolMode.AutoUnderline;
        bool isToolStrikeOut = _annotToolMode == AnnotationToolMode.AutoStrikeOut;
        bool isToolSingleSticky = _annotToolMode == AnnotationToolMode.PlaceSingleSticky;
        bool isToolSticky = _annotToolMode == AnnotationToolMode.PlaceContinuousSticky;

        MsMenuAnnotToolNone.IsChecked = isToolNone;
        MsMenuAnnotToolHighlight.IsChecked = isToolHighlight;
        MsMenuAnnotToolUnderline.IsChecked = isToolUnderline;
        MsMenuAnnotToolStrikeOut.IsChecked = isToolStrikeOut;
        MsMenuAnnotToolSingleSticky.IsChecked = isToolSingleSticky;
        MsMenuAnnotToolSticky.IsChecked = isToolSticky;

        AppleMenuAnnotToolNone.IsChecked = isToolNone;
        AppleMenuAnnotToolHighlight.IsChecked = isToolHighlight;
        AppleMenuAnnotToolUnderline.IsChecked = isToolUnderline;
        AppleMenuAnnotToolStrikeOut.IsChecked = isToolStrikeOut;
        AppleMenuAnnotToolSingleSticky.IsChecked = isToolSingleSticky;
        AppleMenuAnnotToolSticky.IsChecked = isToolSticky;

        MsMenuViewShowAnnotations.IsChecked = _showAnnotationsOnPage;
        AppleMenuViewToggleAnnotations.Text = _showAnnotationsOnPage ? "隐藏批注" : "显示批注";

        if (_annotToolMode != AnnotationToolMode.None)
        {
            (byte r, byte g, byte b) = GetPresetRgb(_annotColorPreset);
            var targetColor = Windows.UI.Color.FromArgb(255, r, g, b);
            if (AnnotationModeDot.Background is not SolidColorBrush currentBrush || currentBrush.Color != targetColor)
                AnnotationModeDot.Background = new SolidColorBrush(targetColor);
            AutomationProperties.SetName(AnnotationModeBanner,
                $"{AnnotationModeText.Text}，当前颜色：{GetPresetDisplayName(_annotColorPreset)}");
        }
    }

    private void SetAnnotationToolMode(AnnotationToolMode mode)
    {
        bool bannerWasVisible = AnnotationModeBanner.IsHitTestVisible;
        _annotToolMode = mode;
        bool animate = AreAnimationsEnabled;
        if (!animate)
        {
            AnnotationModeBanner.OpacityTransition = null;
            AnnotationModeBanner.TranslationTransition = null;
        }
        else
        {
            AnnotationModeBanner.OpacityTransition ??= new ScalarTransition { Duration = TimeSpan.FromMilliseconds(180) };
            AnnotationModeBanner.TranslationTransition ??= new Vector3Transition { Duration = TimeSpan.FromMilliseconds(220) };
        }

        if (mode == AnnotationToolMode.None)
        {
            AnnotationModeBanner.IsHitTestVisible = false;
            ExitAnnotationModeButton.IsEnabled = false;
            ExitAnnotationModeButton.IsTabStop = false;
            AnnotationModeBanner.Opacity = 0.0;
            AnnotationModeBanner.Translation = new Vector3(0f, animate ? -12f : 0f, 32f);
            foreach (PdfPageSurface s in _activeSurfaces)
                s.SetCursor(InputSystemCursorShape.Arrow);
            if (bannerWasVisible)
                DispatcherQueue.TryEnqueue(EnsureReaderFocus);
        }
        else
        {
            (byte r, byte g, byte b) = GetPresetRgb(_annotColorPreset);
            AnnotationModeDot.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, r, g, b));
            AnnotationModeText.Text = mode switch
            {
                AnnotationToolMode.AutoHighlight => "连续标注：划选文本即自动高亮",
                AnnotationToolMode.AutoUnderline => "连续标注：划选文本即自动下划线",
                AnnotationToolMode.AutoStrikeOut => "连续标注：划选文本即自动删除线",
                AnnotationToolMode.PlaceSingleSticky => "便签批注：点击页面任意位置放置便签",
                AnnotationToolMode.PlaceContinuousSticky => "连续便签：点击页面持续放置便签",
                _ => "批注模式"
            };
            AnnotationModeBanner.IsHitTestVisible = true;
            ExitAnnotationModeButton.IsEnabled = true;
            ExitAnnotationModeButton.IsTabStop = true;
            AnnotationModeBanner.Opacity = 1.0;
            AnnotationModeBanner.Translation = new Vector3(0f, 0f, 32f);
            AutomationProperties.SetName(AnnotationModeBanner,
                $"{AnnotationModeText.Text}，当前颜色：{GetPresetDisplayName(_annotColorPreset)}");
        }
        UpdateAnnotationMenuChrome();
    }

    private void ResetAnnotationHistory()
    {
        _activeAnnotationFlyout?.Hide();
        _activeAnnotationFlyout = null;
        _annotUndoStack.Clear();
        _annotRedoStack.Clear();
        _annotStateToken = 0;
        _savedAnnotStateToken = 0;
        _nextAnnotStateToken = 0;
        MarkUnsavedAnnotations(false);
    }

    private int RecordAnnotationMutation(AnnotationHistoryAction action)
    {
        _annotUndoStack.Add(action);
        if (_annotUndoStack.Count > MaxAnnotationHistoryEntries)
            _annotUndoStack.RemoveAt(0);
        _annotRedoStack.Clear();
        _annotStateToken = action.AfterStateToken;
        SyncUnsavedAnnotationsFromHistory();
        UpdateAnnotationMenuChrome();
        return _annotStateToken;
    }

    private void SyncUnsavedAnnotationsFromHistory()
        => MarkUnsavedAnnotations(_annotStateToken != _savedAnnotStateToken);

    private void MarkUnsavedAnnotations(bool dirty)
    {
        if (_hasUnsavedAnnotations == dirty) return;
        _hasUnsavedAnnotations = dirty;
        TabMetadataChanged?.Invoke(this);
        if (_showInspector)
            RefreshInspectorLiveContextFields(force: true);
    }

    private async Task SetShowAnnotationsOnPageAsync(bool show)
    {
        if (_showAnnotationsOnPage == show)
        {
            UpdateAnnotationMenuChrome();
            return;
        }

        _showAnnotationsOnPage = show;
        foreach (PdfPageVm vm in _pages)
            vm.SetShowAnnotations(show);
        UpdateAnnotationMenuChrome();

        _thumbEpoch++;
        _thumbQueue.Clear();
        _thumbInflight.Clear();
        ClearAllThumbnailSources();
        if (_document is not null)
            RefreshThumbnailWindow();

        await RefreshThemeRenderingAsync();
    }

    private async Task LoadAllAnnotationsAsync()
    {
        PdfiumDocument? document = _document;
        if (document is null)
        {
            _allAnnotations.Clear();
            UpdateAnnotationsSidebarListUi();
            return;
        }

        int epoch = ++_annotListEpoch;
        List<PdfPageAnnotation> list;
        try
        {
            list = await Task.Run(() => document.GetAllAnnotations(
                () => epoch != Volatile.Read(ref _annotListEpoch) || !ReferenceEquals(document, Volatile.Read(ref _document))));
        }
        catch
        {
            return;
        }

        if (epoch != _annotListEpoch || !ReferenceEquals(document, _document))
            return;

        _allAnnotations.Clear();
        _allAnnotations.AddRange(list);
        UpdateAnnotationsSidebarListUi();
    }

    private void UpdateAnnotationsSidebarListUi()
    {
        if (_document is null)
        {
            AnnotationsList.ItemsSource = null;
            AnnotationsList.Visibility = Visibility.Collapsed;
            AnnotationsEmptyPanel.Visibility = Visibility.Visible;
            AnnotationsEmptyText.Text = "未打开文档";
        }
        else if (_allAnnotations.Count > 0)
        {
            AnnotationsList.ItemsSource = _allAnnotations.Select(a => new PdfAnnotationListItemVm(a)).ToArray();
            AnnotationsList.Visibility = Visibility.Visible;
            AnnotationsEmptyPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            AnnotationsList.ItemsSource = null;
            AnnotationsList.Visibility = Visibility.Collapsed;
            AnnotationsEmptyPanel.Visibility = Visibility.Visible;
            AnnotationsEmptyText.Text = "此文档暂无批注\n划选文字或在页面右键即可添加批注";
        }

        if (_sidebarTab == SidebarTab.Annotations)
            OutlineCountText.Text = _document is not null && _allAnnotations.Count > 0 ? $"{_allAnnotations.Count} 条" : string.Empty;
        RefreshInspectorLiveContextFields();
    }

    private async void AnnotationsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not PdfAnnotationListItemVm vm || _document is null)
            return;

        try
        {
            double ratio = Math.Clamp(vm.Annotation.Bounds.Top - 0.06, 0.0, 0.92);
            await NavigateWithHistoryAsync(vm.Annotation.PageIndex, ratio, animate: false);
            DismissSidebarIfOverlay();
        }
        catch (Exception ex)
        {
            ShowError("无法跳转到批注", ex.Message);
        }
    }

    private void AnnotationsList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_document is null) return;
        FrameworkElement? sourceEl = e.OriginalSource as FrameworkElement;
        PdfAnnotationListItemVm? vm = sourceEl?.DataContext as PdfAnnotationListItemVm;
        if (vm is null) return;

        PdfPageAnnotation annot = vm.Annotation;
        var flyout = new MenuFlyout();

        var jumpItem = new MenuFlyoutItem { Text = "跳转到此批注", Icon = new FontIcon { Glyph = "\uE72A" } };
        jumpItem.Click += async (_, _) =>
        {
            try
            {
                double ratio = Math.Clamp(annot.Bounds.Top - 0.06, 0.0, 0.92);
                await NavigateWithHistoryAsync(annot.PageIndex, ratio, animate: false);
            }
            catch (Exception ex) { ShowError("无法跳转到批注", ex.Message); }
        };

        var editItem = new MenuFlyoutItem { Text = "编辑批注笔记…", Icon = new FontIcon { Glyph = "\uE70F" } };
        editItem.Click += async (_, _) =>
        {
            try { await ShowAnnotationDialogEditorAsync(annot); }
            catch (Exception ex) { ShowError("无法编辑批注", ex.Message); }
        };

        flyout.Items.Add(jumpItem);
        flyout.Items.Add(editItem);

        if (!string.IsNullOrWhiteSpace(annot.DisplayText))
        {
            var copyItem = new MenuFlyoutItem { Text = "复制批注内容", Icon = new FontIcon { Glyph = "\uE8C8" } };
            copyItem.Click += (_, _) => CopyPlainTextToClipboard(annot.DisplayText);
            flyout.Items.Add(copyItem);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());
        var deleteItem = new MenuFlyoutItem { Text = "删除此批注", Icon = new FontIcon { Glyph = "\uE74D" } };
        deleteItem.Click += async (_, _) =>
        {
            try { await DeleteAnnotationAsync(annot); }
            catch (Exception ex) { ShowError("删除批注失败", ex.Message); }
        };
        flyout.Items.Add(deleteItem);

        UIElement targetList = sender as UIElement ?? AnnotationsList;
        flyout.ShowAt(targetList, new FlyoutShowOptions { Position = e.GetPosition(targetList) });
        e.Handled = true;
    }

    private async Task ApplySelectionMarkupAsync(
        int subtype,
        (byte R, byte G, byte B)? colorOverride = null,
        bool openNoteEditorAfter = false)
    {
        if (_document is null || _selectedRanges.Count == 0) return;

        (byte r, byte g, byte b) = colorOverride ?? GetPresetRgb(_annotColorPreset);
        var ranges = _selectedRanges.ToArray();
        var affected = new List<(int PageIndex, int AnnotIndex, string UniqueName)>();
        var snapshots = new List<AnnotationSnapshot>();
        PdfiumDocument document = _document;

        foreach (var range in ranges)
        {
            if (range.PageIndex < 0 || range.PageIndex >= _pages.Count) continue;
            PdfPageInteractiveData? data = _pages[range.PageIndex].InteractiveData ??
                                           await EnsureInteractiveDataAsync(range.PageIndex);
            if (data is null) continue;

            List<PdfNormalizedRect> rects = data.GetSelectionRects(range.StartChar, range.EndChar);
            if (rects.Count == 0) continue;

            string uid = $"luma-{Guid.NewGuid():N}";
            int createdIdx = await Task.Run(() => document.AddMarkupAnnotation(
                range.PageIndex, subtype, rects, r, g, b, uniqueName: uid));
            if (createdIdx >= 0)
            {
                PdfNormalizedRect bounds = default;
                foreach (PdfNormalizedRect rect in rects)
                    bounds = PdfNormalizedRect.Union(bounds, rect);

                affected.Add((range.PageIndex, createdIdx, uid));
                snapshots.Add(new AnnotationSnapshot
                {
                    PageIndex = range.PageIndex,
                    UniqueName = uid,
                    FallbackAnnotIndex = createdIdx,
                    Subtype = subtype,
                    HitRects = rects.ToArray(),
                    Bounds = bounds,
                    ColorR = r,
                    ColorG = g,
                    ColorB = b
                });
            }
        }

        ClearTextSelection();
        if (affected.Count == 0 || !ReferenceEquals(document, _document))
            return;

        string opLabel = subtype switch
        {
            PdfAnnotationSubtypes.Underline => "下划线批注",
            PdfAnnotationSubtypes.StrikeOut => "删除线批注",
            _ => "高亮批注"
        };
        RecordAnnotationMutation(new AnnotationHistoryAction
        {
            Kind = AnnotationHistoryOpKind.Add,
            Label = opLabel,
            BeforeStateToken = _annotStateToken,
            AfterStateToken = ++_nextAnnotStateToken,
            Items = snapshots
        });

        if (!_showAnnotationsOnPage)
        {
            _showAnnotationsOnPage = true;
            foreach (PdfPageVm vm in _pages)
                vm.SetShowAnnotations(true);
            UpdateAnnotationMenuChrome();
            await RefreshThemeRenderingAsync();
        }
        else
        {
            foreach (int pageIdx in affected.Select(a => a.PageIndex).Distinct())
                await RefreshPageAfterAnnotationChangeAsync(pageIdx);
        }

        await LoadAllAnnotationsAsync();

        if (openNoteEditorAfter && affected.Count > 0)
        {
            var last = affected[^1];
            PdfPageInteractiveData? updatedData = await EnsureInteractiveDataAsync(last.PageIndex);
            PdfPageAnnotation? created = updatedData?.Annotations.FirstOrDefault(a =>
                (!string.IsNullOrEmpty(a.UniqueName) && a.UniqueName == last.UniqueName) ||
                a.AnnotIndex == last.AnnotIndex);
            PdfPageSurface? surface = FindActiveSurfaceByPageIndex(last.PageIndex);
            if (created is not null && surface is not null && surface.ActualWidth > 2 && surface.ActualHeight > 2)
            {
                Point anchor = new(created.Bounds.CenterX * surface.ActualWidth, created.Bounds.Top * surface.ActualHeight);
                ShowAnnotationFlyout(surface, anchor, created, focusEditor: true);
            }
            else if (created is not null)
            {
                await ShowAnnotationDialogEditorAsync(created);
            }
        }
    }

    private async Task CreateStickyNoteAtAsync(PdfPageSurface surface, int pageIndex, double normX, double normY)
    {
        if (_document is null || pageIndex < 0 || pageIndex >= _pages.Count) return;

        (byte r, byte g, byte b) = GetPresetRgb(_annotColorPreset);
        string uid = $"luma-{Guid.NewGuid():N}";
        PdfiumDocument document = _document;
        int createdIdx = await Task.Run(() => document.AddTextNoteAnnotation(
            pageIndex, normX, normY, r, g, b, string.Empty, uniqueName: uid));
        if (createdIdx < 0 || !ReferenceEquals(document, _document))
            return;

        var noteBounds = new PdfNormalizedRect(
            (float)Math.Clamp(normX - 0.012, 0.0, 0.976),
            (float)Math.Clamp(normY - 0.012, 0.0, 0.976),
            0.024f,
            0.024f);
        RecordAnnotationMutation(new AnnotationHistoryAction
        {
            Kind = AnnotationHistoryOpKind.Add,
            Label = "便签批注",
            BeforeStateToken = _annotStateToken,
            AfterStateToken = ++_nextAnnotStateToken,
            Items = new[]
            {
                new AnnotationSnapshot
                {
                    PageIndex = pageIndex,
                    UniqueName = uid,
                    FallbackAnnotIndex = createdIdx,
                    Subtype = PdfAnnotationSubtypes.Text,
                    Bounds = noteBounds,
                    HitRects = new[] { noteBounds },
                    ColorR = r,
                    ColorG = g,
                    ColorB = b
                }
            }
        });

        if (!_showAnnotationsOnPage)
        {
            _showAnnotationsOnPage = true;
            foreach (PdfPageVm vm in _pages)
                vm.SetShowAnnotations(true);
            UpdateAnnotationMenuChrome();
            await RefreshThemeRenderingAsync();
        }
        else
        {
            await RefreshPageAfterAnnotationChangeAsync(pageIndex);
        }

        await LoadAllAnnotationsAsync();

        PdfPageInteractiveData? updatedData = _pages[pageIndex].InteractiveData;
        PdfPageAnnotation? created = updatedData?.Annotations.FirstOrDefault(a =>
            (!string.IsNullOrEmpty(a.UniqueName) && a.UniqueName == uid) ||
            a.AnnotIndex == createdIdx);
        PdfPageSurface? activeSurface = FindActiveSurfaceByPageIndex(pageIndex) ?? surface;
        if (created is not null && activeSurface.ActualWidth > 2 && activeSurface.ActualHeight > 2)
        {
            Point anchor = new(created.Bounds.CenterX * activeSurface.ActualWidth, created.Bounds.CenterY * activeSurface.ActualHeight);
            ShowAnnotationFlyout(activeSurface, anchor, created, focusEditor: true);
        }
    }

    private async Task EditAnnotationAsync(PdfPageAnnotation annot, string newContents, (byte R, byte G, byte B)? newColor)
    {
        if (_document is null || annot.AnnotIndex < 0) return;

        PdfiumDocument document = _document;
        int pageIndex = annot.PageIndex;
        PdfPageAnnotation liveAnnot = annot;
        if (pageIndex >= 0 && pageIndex < _pages.Count && _pages[pageIndex].InteractiveData is PdfPageInteractiveData liveData)
        {
            PdfPageAnnotation? matched = !string.IsNullOrEmpty(annot.UniqueName)
                ? liveData.Annotations.FirstOrDefault(a => a.UniqueName == annot.UniqueName)
                : liveData.Annotations.FirstOrDefault(a => a.AnnotIndex == annot.AnnotIndex);
            if (matched is not null)
                liveAnnot = matched;
        }

        string uid = !string.IsNullOrEmpty(liveAnnot.UniqueName)
            ? liveAnnot.UniqueName
            : await Task.Run(() => document.EnsureAnnotationUniqueName(pageIndex, liveAnnot.AnnotIndex));
        if (!ReferenceEquals(document, _document))
            return;

        string oldContents = (liveAnnot.Contents ?? string.Empty).Replace("\r\n", "\n").Trim();
        (byte R, byte G, byte B) oldColor = (liveAnnot.ColorR, liveAnnot.ColorG, liveAnnot.ColorB);
        string normalizedNew = (newContents ?? string.Empty).Replace("\r\n", "\n").Trim();
        (byte R, byte G, byte B) targetColor = newColor ?? oldColor;

        if (string.Equals(oldContents, normalizedNew, StringComparison.Ordinal) && oldColor == targetColor)
            return;

        bool ok = await Task.Run(() => document.UpdateAnnotationByUniqueName(
            pageIndex, uid, normalizedNew, newColor, liveAnnot.AnnotIndex));
        if (!ok || !ReferenceEquals(document, _document))
            return;

        RecordAnnotationMutation(new AnnotationHistoryAction
        {
            Kind = AnnotationHistoryOpKind.Edit,
            Label = $"修改{liveAnnot.SubtypeLabel}",
            BeforeStateToken = _annotStateToken,
            AfterStateToken = ++_nextAnnotStateToken,
            OldContents = oldContents,
            OldColor = oldColor,
            NewContents = normalizedNew,
            NewColor = targetColor,
            Items = new[]
            {
                new AnnotationSnapshot
                {
                    PageIndex = pageIndex,
                    UniqueName = uid,
                    FallbackAnnotIndex = liveAnnot.AnnotIndex,
                    Subtype = liveAnnot.Subtype,
                    HitRects = liveAnnot.HitRects.ToArray(),
                    Bounds = liveAnnot.Bounds,
                    ColorR = targetColor.R,
                    ColorG = targetColor.G,
                    ColorB = targetColor.B,
                    Contents = normalizedNew,
                    Author = liveAnnot.Author
                }
            }
        });

        await RefreshPageAfterAnnotationChangeAsync(pageIndex);
        await LoadAllAnnotationsAsync();
    }

    private async Task DeleteAnnotationAsync(PdfPageAnnotation annot)
    {
        if (_document is null || annot.AnnotIndex < 0) return;

        PdfiumDocument document = _document;
        int pageIndex = annot.PageIndex;
        string uid = !string.IsNullOrEmpty(annot.UniqueName)
            ? annot.UniqueName
            : $"luma-{Guid.NewGuid():N}";

        bool ok = await Task.Run(() => !string.IsNullOrEmpty(annot.UniqueName)
            ? document.RemoveAnnotationByUniqueName(pageIndex, annot.UniqueName, annot.AnnotIndex)
            : document.RemoveAnnotation(pageIndex, annot.AnnotIndex));
        if (!ok || !ReferenceEquals(document, _document))
            return;

        RecordAnnotationMutation(new AnnotationHistoryAction
        {
            Kind = AnnotationHistoryOpKind.Delete,
            Label = $"删除{annot.SubtypeLabel}",
            BeforeStateToken = _annotStateToken,
            AfterStateToken = ++_nextAnnotStateToken,
            Items = new[]
            {
                new AnnotationSnapshot
                {
                    PageIndex = pageIndex,
                    UniqueName = uid,
                    FallbackAnnotIndex = annot.AnnotIndex,
                    Subtype = annot.Subtype,
                    HitRects = annot.HitRects.ToArray(),
                    Bounds = annot.Bounds,
                    ColorR = annot.ColorR,
                    ColorG = annot.ColorG,
                    ColorB = annot.ColorB,
                    Contents = annot.Contents,
                    Author = annot.Author
                }
            }
        });

        await RefreshPageAfterAnnotationChangeAsync(pageIndex);
        await LoadAllAnnotationsAsync();
    }

    private async Task UndoAnnotationAsync()
    {
        if (_document is null || _annotUndoStack.Count == 0)
            return;

        _activeAnnotationFlyout?.Hide();
        AnnotationHistoryAction action = _annotUndoStack[^1];
        _annotUndoStack.RemoveAt(_annotUndoStack.Count - 1);

        PdfiumDocument document = _document;
        bool applied = await Task.Run(() => ApplyAnnotationHistoryStep(document, action, isUndo: true));
        if (!ReferenceEquals(document, _document))
            return;

        if (!applied)
        {
            UpdateAnnotationMenuChrome();
            ShowError("无法撤销批注", "目标批注已不存在或状态已改变。");
            return;
        }

        _annotRedoStack.Add(action);
        _annotStateToken = action.BeforeStateToken;
        SyncUnsavedAnnotationsFromHistory();
        UpdateAnnotationMenuChrome();

        foreach (int pageIdx in action.Items.Select(i => i.PageIndex).Distinct())
            await RefreshPageAfterAnnotationChangeAsync(pageIdx);
        await LoadAllAnnotationsAsync();
    }

    private async Task RedoAnnotationAsync()
    {
        if (_document is null || _annotRedoStack.Count == 0)
            return;

        _activeAnnotationFlyout?.Hide();
        AnnotationHistoryAction action = _annotRedoStack[^1];
        _annotRedoStack.RemoveAt(_annotRedoStack.Count - 1);

        PdfiumDocument document = _document;
        bool applied = await Task.Run(() => ApplyAnnotationHistoryStep(document, action, isUndo: false));
        if (!ReferenceEquals(document, _document))
            return;

        if (!applied)
        {
            UpdateAnnotationMenuChrome();
            ShowError("无法重做批注", "目标批注已不存在或状态已改变。");
            return;
        }

        _annotUndoStack.Add(action);
        _annotStateToken = action.AfterStateToken;
        SyncUnsavedAnnotationsFromHistory();
        UpdateAnnotationMenuChrome();

        foreach (int pageIdx in action.Items.Select(i => i.PageIndex).Distinct())
            await RefreshPageAfterAnnotationChangeAsync(pageIdx);
        await LoadAllAnnotationsAsync();
    }

    private static bool ApplyAnnotationHistoryStep(PdfiumDocument document, AnnotationHistoryAction action, bool isUndo)
    {
        switch (action.Kind)
        {
            case AnnotationHistoryOpKind.Add:
                if (isUndo)
                {
                    bool anyRemoved = false;
                    for (int i = action.Items.Count - 1; i >= 0; i--)
                    {
                        AnnotationSnapshot item = action.Items[i];
                        if (document.RemoveAnnotationByUniqueName(item.PageIndex, item.UniqueName, item.FallbackAnnotIndex))
                            anyRemoved = true;
                    }
                    return anyRemoved;
                }
                else
                {
                    bool anyRestored = false;
                    foreach (AnnotationSnapshot item in action.Items)
                    {
                        if (RecreateSnapshotAnnotation(document, item) >= 0)
                            anyRestored = true;
                    }
                    return anyRestored;
                }

            case AnnotationHistoryOpKind.Delete:
                if (isUndo)
                {
                    bool anyRestored = false;
                    foreach (AnnotationSnapshot item in action.Items)
                    {
                        if (RecreateSnapshotAnnotation(document, item) >= 0)
                            anyRestored = true;
                    }
                    return anyRestored;
                }
                else
                {
                    bool anyRemoved = false;
                    for (int i = action.Items.Count - 1; i >= 0; i--)
                    {
                        AnnotationSnapshot item = action.Items[i];
                        if (document.RemoveAnnotationByUniqueName(item.PageIndex, item.UniqueName, item.FallbackAnnotIndex))
                            anyRemoved = true;
                    }
                    return anyRemoved;
                }

            case AnnotationHistoryOpKind.Edit:
                if (action.Items.Count == 0) return false;
                AnnotationSnapshot target = action.Items[0];
                string contents = isUndo ? action.OldContents : action.NewContents;
                (byte R, byte G, byte B) color = isUndo ? action.OldColor : action.NewColor;
                return document.UpdateAnnotationByUniqueName(
                    target.PageIndex, target.UniqueName, contents, color, target.FallbackAnnotIndex);

            default:
                return false;
        }
    }

    private static int RecreateSnapshotAnnotation(PdfiumDocument document, AnnotationSnapshot item)
    {
        if (item.Subtype is PdfAnnotationSubtypes.Highlight or PdfAnnotationSubtypes.Underline
            or PdfAnnotationSubtypes.Squiggly or PdfAnnotationSubtypes.StrikeOut)
        {
            IReadOnlyList<PdfNormalizedRect> rects = item.HitRects.Count > 0
                ? item.HitRects
                : (!item.Bounds.IsEmpty ? new[] { item.Bounds } : Array.Empty<PdfNormalizedRect>());
            return document.AddMarkupAnnotation(
                item.PageIndex, item.Subtype, rects,
                item.ColorR, item.ColorG, item.ColorB,
                item.Contents, item.Author, item.UniqueName);
        }

        if (item.Subtype == PdfAnnotationSubtypes.Text)
        {
            return document.AddTextNoteAnnotation(
                item.PageIndex, item.Bounds.CenterX, item.Bounds.CenterY,
                item.ColorR, item.ColorG, item.ColorB,
                item.Contents, item.Author, item.UniqueName);
        }

        return document.RestoreRectAnnotation(
            item.PageIndex, item.Subtype, item.Bounds,
            item.ColorR, item.ColorG, item.ColorB,
            item.Contents, item.Author, item.UniqueName);
    }

    private async Task ShowAnnotationDialogEditorAsync(PdfPageAnnotation annot)
    {
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 110,
            Text = annot.Contents,
            PlaceholderText = "输入批注笔记内容…"
        };
        var stack = new StackPanel { Spacing = 8, Width = 380 };
        if (!string.IsNullOrWhiteSpace(annot.QuotedText))
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"引用内容：“{annot.QuotedText}”",
                Style = (Style)Resources["InspectorKeyTextStyle"],
                TextWrapping = TextWrapping.Wrap
            });
        }
        stack.Children.Add(box);

        var dialog = new ContentDialog
        {
            Title = $"第 {annot.PageIndex + 1} 页 · {annot.SubtypeLabel}",
            Content = stack,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        if (await ShowExclusiveDialogResultAsync(dialog) == ContentDialogResult.Primary)
            await EditAnnotationAsync(annot, box.Text, null);
    }

    private async Task RefreshPageAfterAnnotationChangeAsync(int pageIndex)
    {
        if (_document is null || pageIndex < 0 || pageIndex >= _pages.Count)
            return;

        PdfiumDocument document = _document;
        PdfPageVm pageVm = _pages[pageIndex];
        pageVm.ClearTile();

        PdfPageInteractiveData updatedData = await Task.Run(() => document.GetPageInteractiveData(pageIndex));
        if (!ReferenceEquals(document, _document)) return;
        pageVm.SetInteractiveData(updatedData);

        if (pageIndex < _thumbnails.Count && _thumbnails[pageIndex].Source is not null)
        {
            _thumbnails[pageIndex].Source = null;
            _readyThumbIndices.Remove(pageIndex);
            RefreshThumbnailWindow();
        }

        if (pageVm.PixelWidth > 0 && pageVm.PixelHeight > 0 && _showAnnotationsOnPage)
        {
            bool dark = _invertPageColors;
            int pxW = pageVm.PixelWidth;
            int pxH = pageVm.PixelHeight;
            PooledPageBitmap? pooled = await Task.Run(() =>
                document.TryRenderPagePooled(pageIndex, pxW, pxH, dark, shouldCancel: null, showAnnotations: true));
            if (pooled is not null)
            {
                using (pooled)
                {
                    if (ReferenceEquals(document, _document) &&
                        pxW == pageVm.PixelWidth && pxH == pageVm.PixelHeight)
                    {
                        WriteableBitmap bmp = BitmapFactory.CreateWriteableBitmap(pooled);
                        SetPageSource(pageIndex, bmp, pxW, pxH, pooled.ByteLength);
                    }
                }
            }
        }
        else if (!IsContinuousActive)
        {
            await RenderPagedAsync(clearExistingSources: true, resetScroll: false);
        }

        ScheduleDetailTileRefresh();
    }

    private async Task<bool> SaveDocumentAsync(bool saveAs)
    {
        if (_document is null) return false;

        string targetPath = _document.FilePath;
        if (saveAs)
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = Path.GetFileNameWithoutExtension(_document.FilePath)
            };
            picker.FileTypeChoices.Add("PDF 文档", new[] { ".pdf" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(OwnerWindow!));
            Windows.Storage.StorageFile? file = await picker.PickSaveFileAsync();
            if (file is null || string.IsNullOrWhiteSpace(file.Path))
                return false;
            targetPath = file.Path;
        }

        PdfiumDocument document = _document;
        SetBusy(true, "正在保存 PDF…");
        try
        {
            await Task.Run(() => document.SaveTo(targetPath));
            if (!saveAs || string.Equals(Path.GetFullPath(targetPath), Path.GetFullPath(document.FilePath), StringComparison.OrdinalIgnoreCase))
            {
                _savedAnnotStateToken = _annotStateToken;
                MarkUnsavedAnnotations(false);
                RefreshInspectorStaticDocumentFields();
                RefreshInspectorLiveContextFields(force: true);
            }
            return true;
        }
        catch (Exception ex)
        {
            ShowError("保存 PDF 失败", ex.Message);
            return false;
        }
        finally
        {
            SetBusy(false);
            EnsureReaderFocus();
        }
    }

    // ---------------------------------------------------------------------
    // Full-text search (Ctrl+F bar + sidebar results + page highlights)
    // ---------------------------------------------------------------------

    private void ResetSearchStateUi()
    {
        _searchDebounceTimer?.Stop();
        _isSearching = false;
        _hasCompletedSearchForCurrentQuery = false;
        _cachedDocHasExtractableText = null;
        _searchQueryText = string.Empty;
        _lastExecutedSearchQuery = string.Empty;

        _suppressSearchUiSync = true;
        try
        {
            SidebarSearchBox.Text = string.Empty;
        }
        finally
        {
            _suppressSearchUiSync = false;
        }

        SyncSearchOptionToggles();
        SearchResultsList.ItemsSource = null;
        SetSearchStatusText(string.Empty);
        UpdateSearchSidebarEmptyState();
    }

    private void OpenSidebarSearch()
    {
        if (!_showSidebar)
            SetSidebarVisible(true);

        if (_sidebarTab != SidebarTab.Search)
        {
            SetSidebarTab(SidebarTab.Search, fromUser: true);
        }
        else
        {
            UpdateSearchSidebarEmptyState();
            FocusSidebarSearchBoxReliable();
        }
    }

    private void FocusSidebarSearchBoxReliable()
    {
        if (_isDisposed || !_showSidebar || _sidebarTab != SidebarTab.Search)
            return;

        UpdateLayout();
        if (_document is not null)
        {
            SidebarSearchBox.IsEnabled = true;
            if (FindDescendant<TextBox>(SidebarSearchBox) is TextBox innerTb)
            {
                if (innerTb.Focus(FocusState.Keyboard) && !string.IsNullOrEmpty(innerTb.Text))
                    innerTb.SelectAll();
            }
            else
            {
                SidebarSearchBox.Focus(FocusState.Keyboard);
            }
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_isDisposed || !_showSidebar || _sidebarTab != SidebarTab.Search || _document is null)
                return;
            if (FindDescendant<TextBox>(SidebarSearchBox) is TextBox innerTb)
            {
                if (innerTb.FocusState == FocusState.Unfocused)
                    innerTb.Focus(FocusState.Keyboard);
                if (!string.IsNullOrEmpty(innerTb.Text))
                    innerTb.SelectAll();
            }
            else if (SidebarSearchBox.FocusState == FocusState.Unfocused)
            {
                SidebarSearchBox.Focus(FocusState.Keyboard);
            }
        });
    }

    private async Task UseSelectionForFindAsync()
    {
        if (_document is null || _selectedRanges.Count == 0)
            return;

        string raw = await ExtractSelectedTextAsync();
        if (string.IsNullOrWhiteSpace(raw) || _document is null)
            return;

        string[] lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string firstLine = lines.Length > 0 ? lines[0] : raw.Trim();
        string query = Regex.Replace(firstLine, @"\s+", " ").Trim();
        if (query.Length > 120)
            query = query[..120].TrimEnd();
        if (string.IsNullOrWhiteSpace(query))
            return;

        OpenSidebarSearch();
        SetSearchQueryText(query, triggerSearch: false);
        await ExecuteSearchAsync(query);
    }

    private void SetSearchQueryText(string text, bool triggerSearch)
    {
        _searchQueryText = text;
        _suppressSearchUiSync = true;
        try
        {
            if (SidebarSearchBox.Text != text)
                SidebarSearchBox.Text = text;
        }
        finally
        {
            _suppressSearchUiSync = false;
        }

        UpdateEditAndSearchMenuChrome();
        _searchDebounceTimer?.Stop();

        if (!triggerSearch)
            return;

        if (_document is null || string.IsNullOrWhiteSpace(text))
        {
            _searchEpoch++;
            _isSearching = false;
            _lastExecutedSearchQuery = string.Empty;
            ClearSearchResults();
            return;
        }

        _searchDebounceTimer?.Start();
    }

    private void SyncSearchOptionToggles()
    {
        _suppressSearchUiSync = true;
        try
        {
            SidebarMatchCaseToggle.IsChecked = _searchMatchCase;
            SidebarWholeWordToggle.IsChecked = _searchWholeWord;
        }
        finally
        {
            _suppressSearchUiSync = false;
        }
    }

    private void SetSearchStatusText(string text)
    {
        SidebarSearchStatusText.Text = text;
    }

    private static string FormatSearchMatchTotal(int count)
        => count >= MaxSearchMatches ? $"{MaxSearchMatches}+" : count.ToString(CultureInfo.InvariantCulture);

    private void SidebarSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_suppressSearchUiSync || _document is null || args.Reason == AutoSuggestionBoxTextChangeReason.ProgrammaticChange)
            return;
        SetSearchQueryText(sender.Text, triggerSearch: true);
    }

    private async void SidebarSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        await SubmitOrStepSearchFromBoxAsync(stepBackward: IsModifierDown(VirtualKey.Shift));
    }

    private async void SidebarSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            FocusReaderStage();
            return;
        }

        if (e.Key == VirtualKey.Enter && !e.Handled)
        {
            e.Handled = true;
            await SubmitOrStepSearchFromBoxAsync(stepBackward: IsModifierDown(VirtualKey.Shift));
        }
    }

    private async Task SubmitOrStepSearchFromBoxAsync(bool stepBackward)
    {
        string currentText = _searchQueryText;
        string trimmed = currentText.Trim();
        if (_searchDebounceTimer?.IsRunning == true ||
            (!string.IsNullOrEmpty(trimmed) &&
             !string.Equals(trimmed, _lastExecutedSearchQuery, StringComparison.Ordinal)))
        {
            _searchDebounceTimer?.Stop();
            await ExecuteSearchAsync(currentText);
            return;
        }

        if (_searchMatches.Count == 0 && !string.IsNullOrWhiteSpace(currentText))
        {
            await ExecuteSearchAsync(currentText);
            return;
        }

        await StepSearchMatchAsync(stepBackward ? -1 : +1);
    }

    private async void SearchMatchCaseToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressSearchUiSync) return;
        _searchMatchCase = !_searchMatchCase;
        SyncSearchOptionToggles();
        if (_document is not null && !string.IsNullOrWhiteSpace(_searchQueryText))
        {
            _searchDebounceTimer?.Stop();
            await ExecuteSearchAsync(_searchQueryText);
        }
    }

    private async void SearchWholeWordToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressSearchUiSync) return;
        _searchWholeWord = !_searchWholeWord;
        SyncSearchOptionToggles();
        if (_document is not null && !string.IsNullOrWhiteSpace(_searchQueryText))
        {
            _searchDebounceTimer?.Stop();
            await ExecuteSearchAsync(_searchQueryText);
        }
    }

    private async void SearchPrevButton_Click(object sender, RoutedEventArgs e)
        => await StepSearchMatchAsync(-1);

    private async void SearchNextButton_Click(object sender, RoutedEventArgs e)
        => await StepSearchMatchAsync(+1);

    private async void SearchDebounceTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        await ExecuteSearchAsync(_searchQueryText);
    }

    private void ClearSearchResults()
    {
        foreach (int p in _searchRectsByPage.Keys)
        {
            if (p >= 0 && p < _pages.Count)
                _pages[p].SetSearchOverlays(Array.Empty<PdfNormalizedRect>(), Array.Empty<PdfNormalizedRect>());
        }
        _searchRectsByPage.Clear();
        _searchMatches.Clear();
        _activeSearchMatchIndex = -1;
        _hasCompletedSearchForCurrentQuery = false;
        SearchResultsList.ItemsSource = null;
        SetSearchStatusText(string.Empty);
        UpdateSearchSidebarEmptyState();
        UpdateSidebarChrome();
    }

    private void UpdateSearchSidebarEmptyState()
    {
        if (_searchMatches.Count > 0)
        {
            SearchEmptyPanel.Visibility = Visibility.Collapsed;
            SearchResultsList.Visibility = Visibility.Visible;
            return;
        }

        SearchResultsList.Visibility = Visibility.Collapsed;
        SearchEmptyPanel.Visibility = Visibility.Visible;
        if (_document is null)
        {
            SearchEmptyText.Text = "打开文字矢量型 PDF 后即可在此输入关键词查找";
        }
        else if (_isSearching)
        {
            SearchEmptyText.Text = "正在检索文档文字…";
        }
        else if (!_hasCompletedSearchForCurrentQuery || string.IsNullOrWhiteSpace(_searchQueryText))
        {
            SearchEmptyText.Text = _cachedDocHasExtractableText == false
                ? "此文档未检测到可检索的文字层（仅支持文字矢量型 PDF）"
                : "输入关键词或按 Ctrl+F 查找文档内容";
        }
        else if (_cachedDocHasExtractableText == false)
        {
            SearchEmptyText.Text = "未检测到可检索的文字层（仅支持文字矢量型 PDF，不支持图片扫描件）";
        }
        else
        {
            SearchEmptyText.Text = $"未找到与“{_lastExecutedSearchQuery}”匹配的内容";
        }
    }

    private async Task ExecuteSearchAsync(string query)
    {
        if (_document is null) return;
        string trimmed = query.Trim();
        int epoch = ++_searchEpoch;
        ClearSearchResults();
        if (string.IsNullOrEmpty(trimmed))
        {
            _lastExecutedSearchQuery = string.Empty;
            return;
        }

        _isSearching = true;
        _lastExecutedSearchQuery = trimmed;
        bool matchCase = _searchMatchCase;
        bool matchWholeWord = _searchWholeWord;
        SetSearchStatusText("搜索中…");
        UpdateSearchSidebarEmptyState();

        PdfiumDocument document = _document;
        List<PdfSearchMatch> matches;
        try
        {
            matches = await Task.Run(() => document.SearchDocument(
                trimmed,
                matchCase: matchCase,
                matchWholeWord: matchWholeWord,
                maxMatches: MaxSearchMatches,
                shouldCancel: () => epoch != Volatile.Read(ref _searchEpoch) || !ReferenceEquals(document, Volatile.Read(ref _document))));
        }
        catch (Exception ex)
        {
            if (epoch == _searchEpoch)
            {
                _isSearching = false;
                SetSearchStatusText(string.Empty);
                UpdateSearchSidebarEmptyState();
                ShowError("搜索失败", ex.Message);
            }
            return;
        }

        if (epoch != _searchEpoch || !ReferenceEquals(document, _document))
            return;

        if (matches.Count == 0)
        {
            bool hasText;
            if (_cachedDocHasExtractableText is bool cachedHasText)
            {
                hasText = cachedHasText;
            }
            else
            {
                hasText = await Task.Run(() => document.HasExtractableText());
                if (epoch != _searchEpoch || !ReferenceEquals(document, _document))
                    return;
                _cachedDocHasExtractableText = hasText;
            }

            _isSearching = false;
            _hasCompletedSearchForCurrentQuery = true;
            SetSearchStatusText(hasText ? "0 / 0" : "无文字层");
            UpdateSearchSidebarEmptyState();
            UpdateSidebarChrome();
            return;
        }

        _cachedDocHasExtractableText = true;
        _isSearching = false;
        _hasCompletedSearchForCurrentQuery = true;
        _searchMatches.AddRange(matches);
        foreach (PdfSearchMatch match in _searchMatches)
        {
            if (!_searchRectsByPage.TryGetValue(match.PageIndex, out List<PdfNormalizedRect>? list))
            {
                list = new List<PdfNormalizedRect>();
                _searchRectsByPage[match.PageIndex] = list;
            }
            list.AddRange(match.Rects);
        }

        foreach (KeyValuePair<int, List<PdfNormalizedRect>> pair in _searchRectsByPage)
        {
            if (pair.Key >= 0 && pair.Key < _pages.Count)
                _pages[pair.Key].SetSearchOverlays(pair.Value, Array.Empty<PdfNormalizedRect>());
        }

        SearchResultsList.ItemsSource = _searchMatches;
        UpdateSearchSidebarEmptyState();
        UpdateSidebarChrome();

        int firstAtOrAfterCurrent = _searchMatches.FindIndex(m => m.PageIndex >= _currentPage);
        int targetIdx = firstAtOrAfterCurrent >= 0 ? firstAtOrAfterCurrent : 0;
        await ActivateSearchMatchAsync(targetIdx, pushHistory: false);
    }

    private async Task StepSearchMatchAsync(int delta)
    {
        if (_searchMatches.Count == 0) return;
        int next = _activeSearchMatchIndex < 0
            ? 0
            : (_activeSearchMatchIndex + delta + _searchMatches.Count) % _searchMatches.Count;
        await ActivateSearchMatchAsync(next, pushHistory: true);
    }

    private async void SearchResultsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_suppressSearchListNav || e.ClickedItem is not PdfSearchMatch match)
            return;
        await ActivateSearchMatchAsync(match.MatchIndex, pushHistory: true);
        DismissSidebarIfOverlay();
    }

    private async Task ActivateSearchMatchAsync(int matchIndex, bool pushHistory)
    {
        if (_document is null || matchIndex < 0 || matchIndex >= _searchMatches.Count)
            return;

        if (_activeSearchMatchIndex >= 0 && _activeSearchMatchIndex < _searchMatches.Count)
        {
            int oldPage = _searchMatches[_activeSearchMatchIndex].PageIndex;
            if (_searchRectsByPage.TryGetValue(oldPage, out List<PdfNormalizedRect>? oldList) &&
                oldPage >= 0 && oldPage < _pages.Count)
            {
                _pages[oldPage].SetSearchOverlays(oldList, Array.Empty<PdfNormalizedRect>());
            }
        }

        _activeSearchMatchIndex = matchIndex;
        PdfSearchMatch active = _searchMatches[matchIndex];
        SetSearchStatusText($"{matchIndex + 1} / {FormatSearchMatchTotal(_searchMatches.Count)}");

        if (active.PageIndex >= 0 && active.PageIndex < _pages.Count)
        {
            IReadOnlyList<PdfNormalizedRect> pageMatches = _searchRectsByPage.TryGetValue(active.PageIndex, out List<PdfNormalizedRect>? l)
                ? l
                : Array.Empty<PdfNormalizedRect>();
            _pages[active.PageIndex].SetSearchOverlays(pageMatches, active.Rects);
        }

        _suppressSearchListNav = true;
        try
        {
            SearchResultsList.SelectedIndex = matchIndex;
            SearchResultsList.ScrollIntoView(active);
        }
        finally
        {
            _suppressSearchListNav = false;
        }

        if (IsContinuousActive)
        {
            double ratio = Math.Clamp(active.NormalizedTop - 0.18, 0.0, 0.90);
            if (pushHistory)
                await NavigateWithHistoryAsync(active.PageIndex, ratio, animate: false);
            else
                await NavigateToLocationAsync(active.PageIndex, ratio, animate: false);

            ScrollMatchIntoViewInScroller(ContinuousScroller, active, horizontalOnly: true, centerAlwaysIfScrollable: false);
        }
        else
        {
            await NavigatePagedMatchAsync(active, pushHistory);
        }
    }

    private bool IsPageDisplayedInPagedMode(int pageIndex)
    {
        if (LeftPageBorder.Visibility == Visibility.Visible && LeftPageSurface.PageVm?.PageIndex == pageIndex)
            return true;
        if (RightPageBorder.Visibility == Visibility.Visible && RightPageSurface.PageVm?.PageIndex == pageIndex)
            return true;
        return false;
    }

    private async Task NavigatePagedMatchAsync(PdfSearchMatch active, bool pushHistory)
    {
        if (_document is null)
            return;

        int targetPage = Math.Clamp(active.PageIndex, 0, _document.PageCount - 1);
        bool alreadyDisplayed = IsPageDisplayedInPagedMode(targetPage);

        if (!alreadyDisplayed)
        {
            if (pushHistory)
            {
                NavHistoryEntry current = CaptureCurrentNavEntry();
                if (current.PageIndex != targetPage)
                {
                    if (_backStack.Count == 0 || _backStack[^1].PageIndex != current.PageIndex)
                    {
                        _backStack.Add(current);
                        if (_backStack.Count > MaxHistoryEntries)
                            _backStack.RemoveAt(0);
                    }
                    _forwardStack.Clear();
                }
            }

            _currentPage = targetPage;
            await RenderPagedAsync(clearExistingSources: false, resetScroll: false);
            SyncSidebarSelectionToCurrentPage(scrollIntoView: true);
            UpdatePageChrome();
        }
        else if (_currentPage != targetPage)
        {
            _currentPage = targetPage;
            UpdatePageChrome();
            SyncSidebarSelectionToCurrentPage(scrollIntoView: true);
        }

        ScrollMatchIntoViewInScroller(
            PagedScroller, active,
            horizontalOnly: false,
            centerAlwaysIfScrollable: !alreadyDisplayed);
    }

    private void ScrollMatchIntoViewInScroller(
        ScrollViewer scroller, PdfSearchMatch match, bool horizontalOnly, bool centerAlwaysIfScrollable)
    {
        if (match.Bounds.IsEmpty)
            return;

        PdfPageSurface? surface = FindActiveSurfaceByPageIndex(match.PageIndex);
        if (surface is null)
            return;

        scroller.UpdateLayout();
        if (surface.ActualWidth <= 1 || surface.ActualHeight <= 1 ||
            scroller.ViewportWidth <= 1 || scroller.ViewportHeight <= 1)
        {
            return;
        }

        Rect localRect = new(
            match.Bounds.Left * surface.ActualWidth,
            match.Bounds.Top * surface.ActualHeight,
            Math.Max(4.0, match.Bounds.Width * surface.ActualWidth),
            Math.Max(4.0, match.Bounds.Height * surface.ActualHeight));

        Rect inViewport;
        try
        {
            inViewport = surface.TransformToVisual(scroller).TransformBounds(localRect);
        }
        catch
        {
            return;
        }

        double vw = scroller.ViewportWidth;
        double vh = scroller.ViewportHeight;
        double padX = Math.Min(48.0, vw * 0.16);
        double padY = Math.Min(48.0, vh * 0.16);

        double? targetX = null;
        if (scroller.ScrollableWidth > 2.0 &&
            (centerAlwaysIfScrollable || inViewport.Left < padX || inViewport.Right > vw - padX))
        {
            double matchCenterX = inViewport.Left + inViewport.Width * 0.5;
            double desiredX = Math.Clamp(scroller.HorizontalOffset + matchCenterX - vw * 0.5, 0.0, scroller.ScrollableWidth);
            if (Math.Abs(desiredX - scroller.HorizontalOffset) > 1.0)
                targetX = desiredX;
        }

        double? targetY = null;
        if (!horizontalOnly && scroller.ScrollableHeight > 2.0 &&
            (centerAlwaysIfScrollable || inViewport.Top < padY || inViewport.Bottom > vh - padY))
        {
            double matchCenterY = inViewport.Top + inViewport.Height * 0.5;
            double desiredY = Math.Clamp(scroller.VerticalOffset + matchCenterY - vh * 0.5, 0.0, scroller.ScrollableHeight);
            if (Math.Abs(desiredY - scroller.VerticalOffset) > 1.0)
                targetY = desiredY;
        }

        if (targetX.HasValue || targetY.HasValue)
            scroller.ChangeView(targetX, targetY, null, disableAnimation: true);
    }

    // ---------------------------------------------------------------------
    // Resize handling
    // ---------------------------------------------------------------------

    private void Stage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isInitialized && !_isDisposed && _document is not null)
            RestartResizeTimer();
    }

    private void RestartResizeTimer()
    {
        _resizeTimer?.Stop();
        _resizeTimer?.Start();
    }

    private async void ResizeTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            await HandleResizeAsync();
        }
        catch (Exception ex)
        {
            ShowError("无法调整页面布局", ex.Message);
        }
    }

    private async Task HandleResizeAsync()
    {
        if (_document is null) return;
        _rasterScale = XamlRoot?.RasterizationScale ?? _rasterScale;

        ResetOpticalZoomIfNeeded();
        if (IsContinuousActive)
        {
            VisualCenterAnchor anchor = CaptureVisualCenterAnchor(1.0f);
            if (ApplyContinuousLayout(force: false, clearExistingSources: false, deferRasterization: false))
            {
                RestoreVisualCenterAnchor(anchor, resetOpticalZoom: false);
                HandleScrollChanged();
            }
            else
            {
                UpdatePageChrome();
                RefreshRenderWindow();
                ScheduleDetailTileRefresh();
            }
            SyncScrollerOpticalZoomLimits();
        }
        else
        {
            VisualCenterAnchor anchor = CaptureVisualCenterAnchor(1.0f);
            await RenderPagedAsync(clearExistingSources: false, resetScroll: false, centerAnchor: anchor);
            SyncScrollerOpticalZoomLimits();
        }
    }

    // ---------------------------------------------------------------------
    // Scrolling benchmark / automation
    // ---------------------------------------------------------------------

    private async Task WaitForVisiblePagesReadyAsync(TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (_document is null || !IsContinuousActive) return;
            if (TryGetVisibleRange(out int first, out int last))
            {
                bool ready = true;
                for (int i = first; i <= last; i++)
                {
                    if (_pages[i].Source is not null) continue;
                    ready = false;
                    break;
                }
                if (ready) return;
            }
            await Task.Delay(30);
        }
    }

    private async Task RunBenchmarkAsync()
    {
        TraceLog.Write("RunBenchmarkAsync entered");
        if (_document is null)
        {
            await WriteBenchmarkFailureAsync("没有可供测试的文档。");
            return;
        }

        try
        {
            if (_viewMode != ViewMode.Continuous)
                await SwitchViewModeAsync(ViewMode.Continuous);
            await NavigateToPageAsync(0, animate: false);
            await WaitForVisiblePagesReadyAsync(TimeSpan.FromSeconds(6));
            TraceLog.Write("Visible pages ready");
            SetBusy(false);
            await Task.Delay(350);

            _renderTimes.Clear();
            _frameIntervals.Clear();
            HandleScrollChanged();

            double startOffset = ContinuousScroller.VerticalOffset;
            double maxOffset = ContinuousScroller.ScrollableHeight;
            double speed = _options.ScrollSpeed;
            double duration = _options.Seconds;
            int targetHz = Math.Max(1, GetCurrentDisplayRefreshHz());
            double endOffset = startOffset;
            Exception? frameException = null;

            double lastTimestamp = -1;
            var clock = Stopwatch.StartNew();

            void OnRendering(object? sender, object e)
            {
                try
                {
                    double now = clock.Elapsed.TotalSeconds;
                    if (lastTimestamp >= 0)
                        _frameIntervals.Add(now - lastTimestamp);
                    lastTimestamp = now;

                    double target = Math.Min(maxOffset, startOffset + speed * now);
                    endOffset = target;
                    ContinuousScroller.ChangeView(null, target, null, disableAnimation: true);
                }
                catch (Exception ex)
                {
                    frameException ??= ex;
                }
            }

            CompositionTarget.Rendering += OnRendering;
            TraceLog.Write("Rendering handler attached");
            await Task.Delay(TimeSpan.FromSeconds(duration));
            CompositionTarget.Rendering -= OnRendering;
            clock.Stop();
            TraceLog.Write($"Benchmark wait done, frames={_frameIntervals.Count}");
            if (frameException is not null)
                throw new InvalidOperationException("滚动驱动失败：" + frameException.Message, frameException);

            if (_frameIntervals.Count < 5)
                throw new InvalidOperationException("捕获到的合成帧太少，无法得到有效结果。");

            var intervals = _frameIntervals.ToList();
            double[] sorted = intervals.OrderBy(v => v).ToArray();
            double totalSeconds = intervals.Sum();
            double measuredFps = intervals.Count / totalSeconds;
            double targetIntervalMs = 1000.0 / targetHz;
            double longFrameThreshold = targetIntervalMs * 1.5;
            int longFrames = intervals.Count(v => v * 1000.0 > longFrameThreshold);
            double[] renderTimes = _renderTimes.ToArray();
            double[] sortedRenders = renderTimes.OrderBy(v => v).ToArray();

            string outputPath = ResolveOutputPath("benchmark.json");
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

            var payload = new Dictionary<string, object?>
            {
                ["benchmark"] = true,
                ["file"] = _options.FilePath is not null ? Path.GetFullPath(_options.FilePath) : null,
                ["pageCount"] = _document.PageCount,
                ["mode"] = "continuous",
                ["measuredAt"] = DateTimeOffset.Now,
                ["requestedDurationSeconds"] = duration,
                ["measuredDurationSeconds"] = Math.Round(clock.Elapsed.TotalSeconds, 3),
                ["scrollSpeedDipPerSecond"] = speed,
                ["targetRefreshHz"] = targetHz,
                ["frames"] = intervals.Count,
                ["measuredFps"] = Math.Round(measuredFps, 2),
                ["frameTimeMs"] = new Dictionary<string, object?>
                {
                    ["average"] = Round(intervals.Average() * 1000),
                    ["median"] = Round(Percentile(sorted, 0.50) * 1000),
                    ["p95"] = Round(Percentile(sorted, 0.95) * 1000),
                    ["p99"] = Round(Percentile(sorted, 0.99) * 1000),
                    ["max"] = Round(sorted[^1] * 1000),
                    ["longFrameThreshold"] = Round(longFrameThreshold),
                    ["longFrames"] = longFrames,
                    ["longFramePercent"] = Round(100.0 * longFrames / intervals.Count)
                },
                ["scroll"] = new Dictionary<string, object?>
                {
                    ["startOffsetDip"] = Round(startOffset),
                    ["endOffsetDip"] = Round(endOffset),
                    ["scrollableViewportHeightDip"] = Round(ContinuousScroller.ViewportHeight),
                    ["scrollableHeightDip"] = Round(maxOffset)
                },
                ["pageRendering"] = new Dictionary<string, object?>
                {
                    ["count"] = renderTimes.Length,
                    ["averageMs"] = renderTimes.Length > 0 ? Round(renderTimes.Average()) : null,
                    ["p95Ms"] = renderTimes.Length > 0 ? Round(Percentile(sortedRenders, 0.95)) : null,
                    ["maxMs"] = renderTimes.Length > 0 ? Round(renderTimes.Max()) : null
                },
                ["environment"] = new Dictionary<string, object?>
                {
                    ["machine"] = Environment.MachineName,
                    ["processors"] = Environment.ProcessorCount,
                    ["os"] = RuntimeInformation.OSDescription,
                    ["processArchitecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
                    ["appVersion"] = "1.2.0"
                }
            };

            File.WriteAllText(outputPath,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            TraceLog.Write($"Wrote {outputPath}");

            string csvPath = Path.Combine(Path.GetDirectoryName(outputPath)!,
                Path.GetFileNameWithoutExtension(outputPath) + ".intervals.csv");
            using (var writer = new StreamWriter(csvPath))
            {
                writer.WriteLine("index,interval_ms,interval_refresh_periods");
                for (int i = 0; i < intervals.Count; i++)
                    writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{i},{intervals[i] * 1000:F3},{intervals[i] * targetHz:F3}"));
            }

            await Task.Delay(120);
            TraceLog.Write("Closing window");
            OwnerWindow?.Close();
        }
        catch (Exception ex)
        {
            TraceLog.Write("Benchmark failed: " + ex);
            SetBusy(false);
            await WriteBenchmarkFailureAsync(ex.Message);
        }
    }

    private string ResolveOutputPath(string defaultFileName)
    {
        string path = string.IsNullOrWhiteSpace(_options.OutputPath)
            ? Path.Combine(Environment.CurrentDirectory, defaultFileName)
            : _options.OutputPath;
        return Path.GetFullPath(path);
    }

    private async Task WriteBenchmarkFailureAsync(string message)
    {
        TraceLog.Write("WriteBenchmarkFailureAsync: " + message);
        try
        {
            string outputPath = ResolveOutputPath("benchmark-error.json");
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            var payload = new Dictionary<string, object?>
            {
                ["benchmark"] = true,
                ["error"] = message,
                ["file"] = _options.FilePath,
                ["measuredAt"] = DateTimeOffset.Now
            };
            File.WriteAllText(outputPath,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            await Task.Delay(120);
            OwnerWindow?.Close();
        }
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 0) return 0;
        double position = (sorted.Length - 1) * percentile;
        int lower = (int)Math.Floor(position);
        int upper = (int)Math.Ceiling(position);
        if (lower == upper) return sorted[lower];
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }

    private static double Round(double value) => Math.Round(value, 3);

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    private int GetCurrentDisplayRefreshHz()
    {
        var mode = new DEVMODEW
        {
            dmDeviceName = string.Empty,
            dmFormName = string.Empty,
            dmSize = (short)Marshal.SizeOf<DEVMODEW>()
        };
        if (EnumDisplaySettingsW(null, -1, ref mode) && mode.dmDisplayFrequency > 0)
            return (int)mode.dmDisplayFrequency;
        return 60;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public short dmOrientation;
        public short dmPaperSize;
        public short dmPaperLength;
        public short dmPaperWidth;
        public short dmScale;
        public short dmCopies;
        public short dmDefaultSource;
        public short dmPrintQuality;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNumber, ref DEVMODEW devMode);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(
        IntPtr pidlFolder,
        uint cidl,
        [MarshalAs(UnmanagedType.LPArray)] IntPtr[]? apidl,
        uint dwFlags);
}
