using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;

namespace FeasibilityPoc.Models;

/// <summary>One virtualized two-page spread row in DoubleContinuous mode.</summary>
public sealed class PdfSpreadRowVm : INotifyPropertyChanged
{
    private double _rowHeight;
    private PdfPageVm? _right;

    public required PdfPageVm Left { get; init; }

    public PdfPageVm? Right
    {
        get => _right;
        set
        {
            if (ReferenceEquals(_right, value)) return;
            _right = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RightVisibility));
        }
    }

    public double RowHeight
    {
        get => _rowHeight;
        set
        {
            if (Math.Abs(_rowHeight - value) < 0.001) return;
            _rowHeight = value;
            OnPropertyChanged();
        }
    }

    public Visibility RightVisibility => Right is not null ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
