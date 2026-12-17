using System.ComponentModel;
using FeasibilityPoc.Core;
using FeasibilityPoc.Models;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace FeasibilityPoc.Controls;

public interface IPdfPageSurfaceHost
{
    void RegisterSurface(PdfPageSurface surface);
    void UnregisterSurface(PdfPageSurface surface);
    void OnSurfacePointerPressed(PdfPageSurface surface, PointerRoutedEventArgs e);
    void OnSurfacePointerMoved(PdfPageSurface surface, PointerRoutedEventArgs e);
    void OnSurfacePointerReleased(PdfPageSurface surface, PointerRoutedEventArgs e);
    void OnSurfacePointerCaptureLost(PdfPageSurface surface, PointerRoutedEventArgs e);
    void OnSurfacePointerExited(PdfPageSurface surface);
    void OnSurfaceDoubleTapped(PdfPageSurface surface, DoubleTappedRoutedEventArgs e);
    void OnSurfaceRightTapped(PdfPageSurface surface, RightTappedRoutedEventArgs e);
}

/// <summary>
/// Interactive PDF page surface hosting the base rasterized page, high-zoom detail tile,
/// annotation badges, full-text search highlights, selection highlights, and pointer routing.
/// </summary>
public sealed partial class PdfPageSurface : UserControl
{
    private static readonly InputSystemCursor ArrowCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    private static readonly InputSystemCursor IBeamCursor = InputSystemCursor.Create(InputSystemCursorShape.IBeam);
    private static readonly InputSystemCursor HandCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
    private static readonly InputSystemCursor CrossCursor = InputSystemCursor.Create(InputSystemCursorShape.Cross);

    private static readonly SolidColorBrush TransparentHitBrush = new(Colors.Transparent);
    private static readonly SolidColorBrush SearchFillBrush = new(Color.FromArgb(0x58, 0xFA, 0xCC, 0x15));
    private static readonly SolidColorBrush SearchStrokeBrush = new(Color.FromArgb(0xB0, 0xEA, 0xB3, 0x08));
    private static readonly SolidColorBrush ActiveSearchFillBrush = new(Color.FromArgb(0x78, 0xF9, 0x73, 0x16));
    private static readonly SolidColorBrush ActiveSearchStrokeBrush = new(Color.FromArgb(0xF0, 0xEA, 0x58, 0x0C));
    private static readonly UISettings SharedUiSettings = new();
    private static readonly AccessibilitySettings SharedAccessibility = new();
    private static readonly SolidColorBrush AnnotBadgeStrokeBrush = new(Colors.White);
    private static readonly SolidColorBrush StickyNoteLineBrush = new(Color.FromArgb(0xB8, 0x1E, 0x1E, 0x24));

    private readonly SolidColorBrush _selectionFillBrush = new(ResolveSystemSelectionColor());
    private readonly SolidColorBrush _selectionStrokeBrush = new(Colors.Transparent);
    private readonly Grid _root;
    private readonly Image _baseImage;
    private readonly Canvas _tileCanvas;
    private readonly Image _tileImage;
    private readonly Canvas _overlayCanvas;
    private readonly RectangleGeometry _clipGeometry;

    private PdfPageVm? _vm;
    private IPdfPageSurfaceHost? _host;
    private InputSystemCursorShape _cursorShape = InputSystemCursorShape.Arrow;
    private string? _hoverTip;

    public PdfPageSurface()
    {
        _clipGeometry = new RectangleGeometry();

        _baseImage = new Image
        {
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };

        _tileImage = new Image
        {
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };

        _tileCanvas = new Canvas
        {
            IsHitTestVisible = false
        };
        _tileCanvas.Children.Add(_tileImage);

        _overlayCanvas = new Canvas
        {
            IsHitTestVisible = false
        };

        _root = new Grid
        {
            Background = TransparentHitBrush,
            Clip = _clipGeometry
        };
        _root.Children.Add(_baseImage);
        _root.Children.Add(_tileCanvas);
        _root.Children.Add(_overlayCanvas);

        Content = _root;
        ProtectedCursor = ArrowCursor;

        Loaded += Surface_Loaded;
        Unloaded += Surface_Unloaded;
        ActualThemeChanged += (_, _) =>
        {
            RefreshSelectionBrush();
            SyncOverlays();
        };
        SizeChanged += Surface_SizeChanged;
        DataContextChanged += Surface_DataContextChanged;

        PointerPressed += (_, e) => _host?.OnSurfacePointerPressed(this, e);
        PointerMoved += (_, e) => _host?.OnSurfacePointerMoved(this, e);
        PointerReleased += (_, e) => _host?.OnSurfacePointerReleased(this, e);
        PointerCanceled += (_, e) => _host?.OnSurfacePointerCaptureLost(this, e);
        PointerCaptureLost += (_, e) => _host?.OnSurfacePointerCaptureLost(this, e);
        PointerExited += (_, _) => _host?.OnSurfacePointerExited(this);
        DoubleTapped += (_, e) => _host?.OnSurfaceDoubleTapped(this, e);
        RightTapped += (_, e) => _host?.OnSurfaceRightTapped(this, e);
    }

    public PdfPageVm? PageVm => _vm;

    public void SetCursor(InputSystemCursorShape shape)
    {
        if (_cursorShape == shape) return;
        _cursorShape = shape;
        ProtectedCursor = shape switch
        {
            InputSystemCursorShape.Hand => HandCursor,
            InputSystemCursorShape.IBeam => IBeamCursor,
            InputSystemCursorShape.Cross => CrossCursor,
            _ => ArrowCursor
        };
    }

    public void SetHoverTip(string? tip)
    {
        if (string.Equals(_hoverTip, tip, StringComparison.Ordinal))
            return;
        _hoverTip = tip;
        ToolTipService.SetToolTip(this, string.IsNullOrEmpty(tip) ? null : tip);
    }

    private void Surface_Loaded(object sender, RoutedEventArgs e)
    {
        _host = FindHost();
        _host?.RegisterSurface(this);
        AttachViewModel(DataContext as PdfPageVm);
        UpdateClip();
        RefreshSelectionBrush();
        SyncAllFromVm();
    }

    private static bool IsHighContrastActive()
    {
        try
        {
            return SharedAccessibility.HighContrast;
        }
        catch
        {
            return false;
        }
    }

    private static Color ResolveSystemSelectionColor()
    {
        try
        {
            if (IsHighContrastActive())
            {
                Color hcHighlight = SharedUiSettings.UIElementColor(UIElementType.Highlight);
                return Color.FromArgb(0x6E, hcHighlight.R, hcHighlight.G, hcHighlight.B);
            }

            Color accent = SharedUiSettings.GetColorValue(UIColorType.Accent);
            return Color.FromArgb(0x58, accent.R, accent.G, accent.B);
        }
        catch
        {
            try
            {
                if (Application.Current?.Resources.TryGetValue("SystemAccentColor", out object? value) == true &&
                    value is Color resourceColor)
                {
                    return Color.FromArgb(0x58, resourceColor.R, resourceColor.G, resourceColor.B);
                }
            }
            catch
            {
                // Fall through to the default Windows blue.
            }
        }

        return Color.FromArgb(0x58, 0x00, 0x78, 0xD4);
    }

    private void RefreshSelectionBrush()
    {
        Color target = ResolveSystemSelectionColor();
        if (_selectionFillBrush.Color != target)
            _selectionFillBrush.Color = target;

        Color strokeTarget = Colors.Transparent;
        if (IsHighContrastActive())
        {
            try
            {
                strokeTarget = SharedUiSettings.UIElementColor(UIElementType.Highlight);
            }
            catch
            {
                strokeTarget = Colors.Transparent;
            }
        }
        if (_selectionStrokeBrush.Color != strokeTarget)
            _selectionStrokeBrush.Color = strokeTarget;
    }

    private void Surface_Unloaded(object sender, RoutedEventArgs e)
    {
        _host?.UnregisterSurface(this);
        _host = null;
        AttachViewModel(null);
        SetCursor(InputSystemCursorShape.Arrow);
        SetHoverTip(null);
    }

    private void Surface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateClip();
        SyncTile();
        SyncOverlays();
    }

    private void Surface_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        AttachViewModel(args.NewValue as PdfPageVm);
        SyncAllFromVm();
    }

    private IPdfPageSurfaceHost? FindHost()
    {
        DependencyObject? current = this;
        while (current is not null)
        {
            if (current is IPdfPageSurfaceHost host)
                return host;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void AttachViewModel(PdfPageVm? next)
    {
        if (ReferenceEquals(_vm, next)) return;
        if (_vm is not null)
            _vm.PropertyChanged -= ViewModel_PropertyChanged;
        _vm = next;
        if (_vm is not null)
            _vm.PropertyChanged += ViewModel_PropertyChanged;
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PdfPageVm.Source):
                _baseImage.Source = _vm?.Source;
                break;
            case nameof(PdfPageVm.TileRevision):
                SyncTile();
                break;
            case nameof(PdfPageVm.OverlayRevision):
            case nameof(PdfPageVm.Width):
            case nameof(PdfPageVm.Height):
                SyncTile();
                SyncOverlays();
                break;
        }
    }

    private void UpdateClip()
    {
        double w = ActualWidth > 0 ? ActualWidth : (_vm?.Width ?? 0);
        double h = ActualHeight > 0 ? ActualHeight : (_vm?.Height ?? 0);
        _clipGeometry.Rect = new Rect(0, 0, Math.Max(0, w), Math.Max(0, h));
    }

    private void SyncAllFromVm()
    {
        _baseImage.Source = _vm?.Source;
        SyncTile();
        SyncOverlays();
    }

    private void SyncTile()
    {
        if (_vm is null || _vm.TileSource is null || _vm.TileWidth <= 0 || _vm.TileHeight <= 0)
        {
            _tileImage.Source = null;
            _tileImage.Visibility = Visibility.Collapsed;
            return;
        }

        _tileImage.Source = _vm.TileSource;
        _tileImage.Width = _vm.TileWidth;
        _tileImage.Height = _vm.TileHeight;
        Canvas.SetLeft(_tileImage, _vm.TileLeft);
        Canvas.SetTop(_tileImage, _vm.TileTop);
        _tileImage.Visibility = Visibility.Visible;
    }

    private void SyncOverlays()
    {
        _overlayCanvas.Children.Clear();
        if (_vm is null) return;

        double w = ActualWidth > 1 ? ActualWidth : _vm.Width;
        double h = ActualHeight > 1 ? ActualHeight : _vm.Height;
        if (w <= 1 || h <= 1) return;

        // 1. Subtle note/sticky-note indicators when annotations are visible
        IReadOnlyList<PdfPageAnnotation>? annots = _vm.ShowAnnotations ? _vm.InteractiveData?.Annotations : null;
        if (annots is not null && annots.Count > 0)
        {
            for (int i = 0; i < annots.Count; i++)
            {
                PdfPageAnnotation annot = annots[i];
                PdfNormalizedRect bounds = annot.Bounds;
                if (annot.IsStickyNote)
                {
                    var noteFill = new SolidColorBrush(Color.FromArgb(0xF2, annot.ColorR, annot.ColorG, annot.ColorB));
                    var lines = new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Spacing = 2.5
                    };
                    lines.Children.Add(new Rectangle { Width = 10, Height = 1.6, RadiusX = 0.8, RadiusY = 0.8, Fill = StickyNoteLineBrush });
                    lines.Children.Add(new Rectangle { Width = 8, Height = 1.6, RadiusX = 0.8, RadiusY = 0.8, HorizontalAlignment = HorizontalAlignment.Left, Fill = StickyNoteLineBrush });

                    var noteIcon = new Border
                    {
                        Width = 18,
                        Height = 18,
                        CornerRadius = new CornerRadius(4),
                        Background = noteFill,
                        BorderBrush = AnnotBadgeStrokeBrush,
                        BorderThickness = new Thickness(1.25),
                        Child = lines
                    };
                    double nx = Math.Clamp(bounds.CenterX * w - 9, 2, Math.Max(2, w - 20));
                    double ny = Math.Clamp(bounds.CenterY * h - 9, 2, Math.Max(2, h - 20));
                    Canvas.SetLeft(noteIcon, nx);
                    Canvas.SetTop(noteIcon, ny);
                    _overlayCanvas.Children.Add(noteIcon);
                }
                else if (annot.HasNoteText)
                {
                    var badgeFill = new SolidColorBrush(Color.FromArgb(0xEC, annot.ColorR, annot.ColorG, annot.ColorB));
                    double badgeX = Math.Clamp(bounds.Right * w - 5, 2, Math.Max(2, w - 12));
                    double badgeY = Math.Clamp(bounds.Top * h - 4, 2, Math.Max(2, h - 12));
                    var badge = new Rectangle
                    {
                        Width = 9,
                        Height = 9,
                        RadiusX = 2.5,
                        RadiusY = 2.5,
                        Fill = badgeFill,
                        Stroke = AnnotBadgeStrokeBrush,
                        StrokeThickness = 1
                    };
                    Canvas.SetLeft(badge, badgeX);
                    Canvas.SetTop(badge, badgeY);
                    _overlayCanvas.Children.Add(badge);
                }
            }
        }

        // 2. Non-active search hits (translucent yellow)
        if (_vm.SearchRects.Count > 0)
        {
            for (int i = 0; i < _vm.SearchRects.Count; i++)
                AddHighlightRect(_vm.SearchRects[i], w, h, SearchFillBrush, SearchStrokeBrush, 1.0, 2.0, inflate: 0.5);
        }

        // 3. Active search hit (warm orange with stronger border)
        if (_vm.ActiveSearchRects.Count > 0)
        {
            for (int i = 0; i < _vm.ActiveSearchRects.Count; i++)
                AddHighlightRect(_vm.ActiveSearchRects[i], w, h, ActiveSearchFillBrush, ActiveSearchStrokeBrush, 1.5, 2.5, inflate: 1.5);
        }

        // 4. Text selection rectangles (follow the Windows system accent color)
        if (_vm.SelectionRects.Count > 0)
        {
            RefreshSelectionBrush();
            bool highContrast = IsHighContrastActive();
            for (int i = 0; i < _vm.SelectionRects.Count; i++)
                AddHighlightRect(_vm.SelectionRects[i], w, h, _selectionFillBrush,
                    stroke: highContrast ? _selectionStrokeBrush : null,
                    strokeThickness: highContrast ? 1.25 : 0, radius: 1.5, inflate: 0.5);
        }
    }

    private void AddHighlightRect(
        PdfNormalizedRect norm, double pageW, double pageH,
        Brush fill, Brush? stroke, double strokeThickness, double radius, double inflate)
    {
        double left = Math.Max(0, norm.Left * pageW - inflate);
        double top = Math.Max(0, norm.Top * pageH - inflate);
        double right = Math.Min(pageW, norm.Right * pageW + inflate);
        double bottom = Math.Min(pageH, norm.Bottom * pageH + inflate);
        double rectW = Math.Max(1.0, right - left);
        double rectH = Math.Max(1.0, bottom - top);

        var rect = new Rectangle
        {
            Width = rectW,
            Height = rectH,
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = strokeThickness,
            RadiusX = radius,
            RadiusY = radius
        };
        Canvas.SetLeft(rect, left);
        Canvas.SetTop(rect, top);
        _overlayCanvas.Children.Add(rect);
    }
}