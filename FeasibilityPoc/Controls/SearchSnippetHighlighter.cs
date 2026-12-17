using FeasibilityPoc.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace FeasibilityPoc.Controls;

/// <summary>
/// Attached helper that renders a <see cref="PdfSearchMatch"/> snippet inside a <see cref="TextBlock"/>
/// with the matched substring visually highlighted in bold accent color.
/// </summary>
public static class SearchSnippetHighlighter
{
    public static readonly DependencyProperty MatchProperty =
        DependencyProperty.RegisterAttached(
            "Match",
            typeof(PdfSearchMatch),
            typeof(SearchSnippetHighlighter),
            new PropertyMetadata(null, OnMatchChanged));

    public static readonly DependencyProperty HighlightBrushProperty =
        DependencyProperty.RegisterAttached(
            "HighlightBrush",
            typeof(Brush),
            typeof(SearchSnippetHighlighter),
            new PropertyMetadata(null, OnHighlightBrushChanged));

    public static PdfSearchMatch? GetMatch(DependencyObject obj)
        => (PdfSearchMatch?)obj.GetValue(MatchProperty);

    public static void SetMatch(DependencyObject obj, PdfSearchMatch? value)
        => obj.SetValue(MatchProperty, value);

    public static Brush? GetHighlightBrush(DependencyObject obj)
        => (Brush?)obj.GetValue(HighlightBrushProperty);

    public static void SetHighlightBrush(DependencyObject obj, Brush? value)
        => obj.SetValue(HighlightBrushProperty, value);

    private static void OnMatchChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock textBlock)
            RenderInlines(textBlock, e.NewValue as PdfSearchMatch);
    }

    private static void OnHighlightBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock textBlock)
            RenderInlines(textBlock, GetMatch(textBlock));
    }

    private static void RenderInlines(TextBlock textBlock, PdfSearchMatch? match)
    {
        textBlock.Inlines.Clear();
        if (match is null)
            return;

        if (string.IsNullOrEmpty(match.SnippetMatch))
        {
            if (!string.IsNullOrEmpty(match.Snippet))
                textBlock.Inlines.Add(new Run { Text = match.Snippet });
            return;
        }

        if (!string.IsNullOrEmpty(match.SnippetPrefix))
            textBlock.Inlines.Add(new Run { Text = match.SnippetPrefix });

        var highlightRun = new Run
        {
            Text = match.SnippetMatch,
            FontWeight = FontWeights.Bold
        };
        if ((GetHighlightBrush(textBlock) ?? TryResolveAccentBrush()) is Brush accentBrush)
            highlightRun.Foreground = accentBrush;

        textBlock.Inlines.Add(highlightRun);

        if (!string.IsNullOrEmpty(match.SnippetSuffix))
            textBlock.Inlines.Add(new Run { Text = match.SnippetSuffix });
    }

    private static Brush? TryResolveAccentBrush()
    {
        if (Application.Current?.Resources is ResourceDictionary resources &&
            resources.TryGetValue("AccentTextFillColorPrimaryBrush", out object? value) &&
            value is Brush brush)
        {
            return brush;
        }
        return new SolidColorBrush(Color.FromArgb(255, 217, 119, 6));
    }
}
