using System.ComponentModel;
using System.Runtime.CompilerServices;
using FeasibilityPoc.Core;
using Microsoft.UI.Xaml.Media;

namespace FeasibilityPoc.Models;

/// <summary>ViewModel for one PDF page across continuous and paged views.</summary>
public sealed class PdfPageVm : INotifyPropertyChanged
{
    private double _width;
    private double _height;
    private ImageSource? _source;

    public PdfPageVm(int pageIndex)
    {
        PageIndex = pageIndex;
    }

    public int PageIndex { get; }
    public int PixelWidth { get; private set; }
    public int PixelHeight { get; private set; }
    public int RenderedPixelWidth { get; private set; }
    public int RenderedPixelHeight { get; private set; }

    public bool HasCurrentResolutionSource
        => _source is not null && RenderedPixelWidth == PixelWidth && RenderedPixelHeight == PixelHeight;

    public double Width
    {
        get => _width;
        private set
        {
            if (Math.Abs(_width - value) < 0.001) return;
            _width = value;
            OnPropertyChanged();
        }
    }

    public double Height
    {
        get => _height;
        private set
        {
            if (Math.Abs(_height - value) < 0.001) return;
            _height = value;
            OnPropertyChanged();
        }
    }

    public ImageSource? Source
    {
        get => _source;
        set
        {
            if (ReferenceEquals(_source, value)) return;
            _source = value;
            OnPropertyChanged();
        }
    }

    // High-zoom viewport detail tile state
    public ImageSource? TileSource { get; private set; }
    public double TileLeft { get; private set; }
    public double TileTop { get; private set; }
    public double TileWidth { get; private set; }
    public double TileHeight { get; private set; }
    public int TileVirtualPagePxW { get; private set; }
    public int TileVirtualPagePxH { get; private set; }
    public int TilePxX { get; private set; }
    public int TilePxY { get; private set; }
    public int TilePxW { get; private set; }
    public int TilePxH { get; private set; }
    public int TileRevision { get; private set; }

    // Interactive metadata & overlay highlights
    public PdfPageInteractiveData? InteractiveData { get; private set; }
    public bool ShowAnnotations { get; private set; } = true;
    public IReadOnlyList<PdfNormalizedRect> SearchRects { get; private set; } = Array.Empty<PdfNormalizedRect>();
    public IReadOnlyList<PdfNormalizedRect> ActiveSearchRects { get; private set; } = Array.Empty<PdfNormalizedRect>();
    public IReadOnlyList<PdfNormalizedRect> SelectionRects { get; private set; } = Array.Empty<PdfNormalizedRect>();
    public int OverlayRevision { get; private set; }

    public void SetLayout(double width, double height, int pixelWidth, int pixelHeight)
    {
        bool layoutChanged = Math.Abs(_width - width) >= 0.001 ||
                             Math.Abs(_height - height) >= 0.001 ||
                             PixelWidth != pixelWidth ||
                             PixelHeight != pixelHeight;

        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        Width = width;
        Height = height;

        if (layoutChanged)
            ClearTile();
    }

    public void SetSource(ImageSource? source, int renderedPixelWidth, int renderedPixelHeight)
    {
        RenderedPixelWidth = source is not null ? renderedPixelWidth : 0;
        RenderedPixelHeight = source is not null ? renderedPixelHeight : 0;
        Source = source;
        if (source is null)
            ClearTile();
    }

    public void SetTile(
        ImageSource source,
        double left, double top, double width, double height,
        int virtualPagePxW, int virtualPagePxH,
        int tilePxX, int tilePxY, int tilePxW, int tilePxH)
    {
        TileSource = source;
        TileLeft = left;
        TileTop = top;
        TileWidth = width;
        TileHeight = height;
        TileVirtualPagePxW = virtualPagePxW;
        TileVirtualPagePxH = virtualPagePxH;
        TilePxX = tilePxX;
        TilePxY = tilePxY;
        TilePxW = tilePxW;
        TilePxH = tilePxH;
        TileRevision++;
        OnPropertyChanged(nameof(TileRevision));
    }

    public void ClearTile()
    {
        if (TileSource is null && TilePxW == 0 && TilePxH == 0)
            return;
        TileSource = null;
        TileLeft = TileTop = TileWidth = TileHeight = 0;
        TileVirtualPagePxW = TileVirtualPagePxH = 0;
        TilePxX = TilePxY = TilePxW = TilePxH = 0;
        TileRevision++;
        OnPropertyChanged(nameof(TileRevision));
    }

    public bool CoversViewportTile(int virtualPxW, int virtualPxH, int reqX, int reqY, int reqW, int reqH)
        => TileSource is not null &&
           TileVirtualPagePxW == virtualPxW &&
           TileVirtualPagePxH == virtualPxH &&
           TilePxX <= reqX &&
           TilePxY <= reqY &&
           TilePxX + TilePxW >= reqX + reqW &&
           TilePxY + TilePxH >= reqY + reqH;

    public void SetInteractiveData(PdfPageInteractiveData? data)
    {
        if (ReferenceEquals(InteractiveData, data)) return;
        InteractiveData = data;
        OverlayRevision++;
        OnPropertyChanged(nameof(OverlayRevision));
    }

    public void SetShowAnnotations(bool show)
    {
        if (ShowAnnotations == show) return;
        ShowAnnotations = show;
        OverlayRevision++;
        OnPropertyChanged(nameof(OverlayRevision));
    }

    public void SetSearchOverlays(IReadOnlyList<PdfNormalizedRect> matches, IReadOnlyList<PdfNormalizedRect> active)
    {
        if (SearchRects.Count == 0 && matches.Count == 0 &&
            ActiveSearchRects.Count == 0 && active.Count == 0)
            return;
        SearchRects = matches;
        ActiveSearchRects = active;
        OverlayRevision++;
        OnPropertyChanged(nameof(OverlayRevision));
    }

    public void SetSelectionRects(IReadOnlyList<PdfNormalizedRect> rects)
    {
        if (SelectionRects.Count == 0 && rects.Count == 0)
            return;
        SelectionRects = rects;
        OverlayRevision++;
        OnPropertyChanged(nameof(OverlayRevision));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
