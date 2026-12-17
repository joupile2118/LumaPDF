using FeasibilityPoc.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace FeasibilityPoc.Models;

/// <summary>Sidebar list item representing one PDF annotation across the document.</summary>
public sealed class PdfAnnotationListItemVm
{
    public PdfAnnotationListItemVm(PdfPageAnnotation annotation)
    {
        Annotation = annotation;
        ColorBrush = new SolidColorBrush(Color.FromArgb(255, annotation.ColorR, annotation.ColorG, annotation.ColorB));
        HeaderLabel = string.IsNullOrWhiteSpace(annotation.Author)
            ? $"第 {annotation.PageIndex + 1} 页 · {annotation.SubtypeLabel}"
            : $"第 {annotation.PageIndex + 1} 页 · {annotation.SubtypeLabel} · {annotation.Author}";
        QuotedPreview = string.IsNullOrWhiteSpace(annotation.QuotedText)
            ? string.Empty
            : $"“{annotation.QuotedText}”";
        Contents = annotation.Contents;
        AccessibleName = string.Join(" · ", new[] { HeaderLabel, QuotedPreview, Contents }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    public PdfPageAnnotation Annotation { get; }
    public SolidColorBrush ColorBrush { get; }
    public string HeaderLabel { get; }
    public string QuotedPreview { get; }
    public string Contents { get; }
    public string AccessibleName { get; }
    public Visibility QuotedVisibility => string.IsNullOrEmpty(QuotedPreview) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ContentsVisibility => string.IsNullOrEmpty(Contents) ? Visibility.Collapsed : Visibility.Visible;
}
