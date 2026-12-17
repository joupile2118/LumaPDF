using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace FeasibilityPoc.Models;

/// <summary>One virtualized page thumbnail item in the sidebar.</summary>
public sealed class PdfThumbnailVm : INotifyPropertyChanged
{
    private ImageSource? _source;
    private bool _isSelected;

    public PdfThumbnailVm(int pageIndex, double width, double height, int pixelWidth, int pixelHeight)
    {
        PageIndex = pageIndex;
        PageLabel = $"{pageIndex + 1}";
        Width = width;
        Height = height;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
    }

    public int PageIndex { get; }
    public string PageLabel { get; }
    public string AccessibleName => $"第 {PageIndex + 1} 页缩略图";
    public double Width { get; }
    public double Height { get; }
    public int PixelWidth { get; }
    public int PixelHeight { get; }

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

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedRingVisibility));
            OnPropertyChanged(nameof(SelectedRingOpacity));
            OnPropertyChanged(nameof(LabelOpacity));
        }
    }

    public Visibility SelectedRingVisibility => _isSelected ? Visibility.Visible : Visibility.Collapsed;
    public double SelectedRingOpacity => _isSelected ? 1.0 : 0.0;
    public double LabelOpacity => _isSelected ? 1.0 : 0.68;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
