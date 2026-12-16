using System.Buffers;
using System.Text;
using System.Threading;

namespace FeasibilityPoc.Core;

/// <summary>Normalized [0..1] display-oriented bounding rectangle on a page (top-left origin).</summary>
public readonly record struct PdfNormalizedRect(float Left, float Top, float Width, float Height)
{
    public float Right => Left + Width;
    public float Bottom => Top + Height;
    public float CenterX => Left + Width * 0.5f;
    public float CenterY => Top + Height * 0.5f;
    public bool IsEmpty => Width <= 0.00005f || Height <= 0.00005f;

    public bool Contains(double x, double y, double pad = 0.0)
        => !IsEmpty &&
           x >= Left - pad &&
           x <= Right + pad &&
           y >= Top - pad &&
           y <= Bottom + pad;

    public bool Intersects(PdfNormalizedRect other)
        => !IsEmpty && !other.IsEmpty &&
           Left <= other.Right &&
           Right >= other.Left &&
           Top <= other.Bottom &&
           Bottom >= other.Top;

    public static PdfNormalizedRect Union(PdfNormalizedRect a, PdfNormalizedRect b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;
        float left = Math.Min(a.Left, b.Left);
        float top = Math.Min(a.Top, b.Top);
        float right = Math.Max(a.Right, b.Right);
        float bottom = Math.Max(a.Bottom, b.Bottom);
        return new PdfNormalizedRect(left, top, Math.Max(0f, right - left), Math.Max(0f, bottom - top));
    }
}

/// <summary>Link destination category.</summary>
public enum PdfLinkKind
{
    Internal = 0,
    ExternalUri = 1
}

/// <summary>Interactive hyperlink region on a PDF page.</summary>
public sealed class PdfPageLink
{
    public PdfNormalizedRect Bounds { get; init; }
    public IReadOnlyList<PdfNormalizedRect> HitRects { get; init; } = Array.Empty<PdfNormalizedRect>();
    public PdfLinkKind Kind { get; init; }
    public int TargetPageIndex { get; init; } = -1;
    public float? TargetTop { get; init; }
    public float TargetNormalizedTop { get; init; }
    public string? Uri { get; init; }

    public bool HitTest(double normX, double normY)
    {
        if (HitRects.Count > 0)
        {
            for (int i = 0; i < HitRects.Count; i++)
            {
                if (HitRects[i].Contains(normX, normY, pad: 0.0015))
                    return true;
            }
            return false;
        }
        return Bounds.Contains(normX, normY, pad: 0.0015);
    }
}

/// <summary>PDFium annotation subtype codes used for reading and creating annotations.</summary>
public static class PdfAnnotationSubtypes
{
    public const int Unknown = 0;
    public const int Text = 1;
    public const int Link = 2;
    public const int FreeText = 3;
    public const int Line = 4;
    public const int Square = 5;
    public const int Circle = 6;
    public const int Highlight = 9;
    public const int Underline = 10;
    public const int Squiggly = 11;
    public const int StrikeOut = 12;
    public const int Stamp = 13;
    public const int Caret = 14;
    public const int Ink = 15;
    public const int Popup = 16;
    public const int Widget = 20;
}

/// <summary>Non-link PDF annotation (highlights, underlines, strikeouts, sticky notes, etc.).</summary>
public sealed class PdfPageAnnotation
{
    public int PageIndex { get; init; }
    public int AnnotIndex { get; init; } = -1;
    public string UniqueName { get; init; } = string.Empty;
    public PdfNormalizedRect Bounds { get; init; }
    public IReadOnlyList<PdfNormalizedRect> HitRects { get; init; } = Array.Empty<PdfNormalizedRect>();
    public int Subtype { get; init; }
    public string SubtypeLabel { get; init; } = "批注";
    public string Author { get; init; } = string.Empty;
    public string Contents { get; init; } = string.Empty;
    public string QuotedText { get; init; } = string.Empty;
    public byte ColorR { get; init; } = 250;
    public byte ColorG { get; init; } = 204;
    public byte ColorB { get; init; } = 21;
    public byte ColorA { get; init; } = 255;

    public bool IsStickyNote => Subtype == PdfAnnotationSubtypes.Text;
    public bool IsTextMarkup => Subtype is PdfAnnotationSubtypes.Highlight or PdfAnnotationSubtypes.Underline or PdfAnnotationSubtypes.Squiggly or PdfAnnotationSubtypes.StrikeOut;
    public bool HasNoteText => !string.IsNullOrWhiteSpace(Contents);
    public string DisplayText => HasNoteText ? Contents : QuotedText;

    public bool HitTest(double normX, double normY)
    {
        double pad = IsStickyNote ? 0.006 : 0.002;
        if (HitRects.Count > 0)
        {
            for (int i = 0; i < HitRects.Count; i++)
            {
                if (HitRects[i].Contains(normX, normY, pad))
                    return true;
            }
            return false;
        }
        return Bounds.Contains(normX, normY, pad);
    }
}

/// <summary>Cached per-page character stream, bounding boxes, hyperlinks, and annotations.</summary>
public sealed class PdfPageInteractiveData
{
    private enum CharCategory
    {
        Whitespace,
        AsciiWord,
        CjkChar,
        Punctuation
    }

    public int PageIndex { get; init; }
    public int[] Codepoints { get; init; } = Array.Empty<int>();
    public PdfNormalizedRect[] CharBoxes { get; init; } = Array.Empty<PdfNormalizedRect>();
    public IReadOnlyList<PdfPageLink> Links { get; init; } = Array.Empty<PdfPageLink>();
    public IReadOnlyList<PdfPageAnnotation> Annotations { get; init; } = Array.Empty<PdfPageAnnotation>();

    public int CharCount => Codepoints.Length;

    public PdfPageLink? HitTestLink(double normX, double normY)
    {
        for (int i = Links.Count - 1; i >= 0; i--)
        {
            if (Links[i].HitTest(normX, normY))
                return Links[i];
        }
        return null;
    }

    public PdfPageAnnotation? HitTestAnnotation(double normX, double normY)
    {
        for (int i = Annotations.Count - 1; i >= 0; i--)
        {
            if (Annotations[i].HitTest(normX, normY))
                return Annotations[i];
        }
        return null;
    }

    public int HitTestCharIndex(double normX, double normY, bool snapForDrag)
    {
        int count = CharBoxes.Length;
        if (count == 0) return -1;

        for (int i = 0; i < count; i++)
        {
            PdfNormalizedRect box = CharBoxes[i];
            if (!box.IsEmpty && box.Contains(normX, normY, pad: 0.0025))
                return i;
        }

        if (!snapForDrag)
        {
            int bestNear = -1;
            double bestDistSq = double.MaxValue;
            for (int i = 0; i < count; i++)
            {
                PdfNormalizedRect box = CharBoxes[i];
                if (box.IsEmpty) continue;
                double dx = normX < box.Left ? box.Left - normX : (normX > box.Right ? normX - box.Right : 0);
                double dy = normY < box.Top ? box.Top - normY : (normY > box.Bottom ? normY - box.Bottom : 0);
                double tolX = Math.Max(0.005, box.Height * 0.35);
                double tolY = Math.Max(0.004, box.Height * 0.25);
                if (dx <= tolX && dy <= tolY)
                {
                    double distSq = dx * dx + dy * dy;
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        bestNear = i;
                    }
                }
            }
            return bestNear;
        }

        int firstVisible = -1;
        int lastVisible = -1;
        float minTop = float.MaxValue;
        float maxBottom = float.MinValue;
        for (int i = 0; i < count; i++)
        {
            PdfNormalizedRect box = CharBoxes[i];
            if (box.IsEmpty) continue;
            if (firstVisible < 0) firstVisible = i;
            lastVisible = i;
            if (box.Top < minTop) minTop = box.Top;
            if (box.Bottom > maxBottom) maxBottom = box.Bottom;
        }

        if (firstVisible < 0) return -1;
        if (normY < minTop - 0.02) return firstVisible;
        if (normY > maxBottom + 0.02) return lastVisible;

        int bestOnLine = -1;
        double bestXDist = double.MaxValue;
        double bestCenterYDist = double.MaxValue;
        for (int i = 0; i < count; i++)
        {
            PdfNormalizedRect box = CharBoxes[i];
            if (box.IsEmpty) continue;
            float yPad = Math.Max(0.004f, box.Height * 0.6f);
            if (normY >= box.Top - yPad && normY <= box.Bottom + yPad)
            {
                double xDist = normX < box.Left ? box.Left - normX : (normX > box.Right ? normX - box.Right : 0);
                double yDist = Math.Abs(normY - box.CenterY);
                if (xDist < bestXDist - 0.0005 || (Math.Abs(xDist - bestXDist) <= 0.0005 && yDist < bestCenterYDist))
                {
                    bestXDist = xDist;
                    bestCenterYDist = yDist;
                    bestOnLine = i;
                }
            }
        }
        if (bestOnLine >= 0) return bestOnLine;

        // Fallback: find vertically closest line within 1.5x line height, then pick closest X
        double minLineDy = double.MaxValue;
        float closestHeight = 0.02f;
        for (int i = 0; i < count; i++)
        {
            PdfNormalizedRect box = CharBoxes[i];
            if (box.IsEmpty) continue;
            double dy = normY < box.Top ? box.Top - normY : (normY > box.Bottom ? normY - box.Bottom : 0);
            if (dy < minLineDy)
            {
                minLineDy = dy;
                closestHeight = box.Height;
            }
        }

        int bestOverall = -1;
        double bestScore = double.MaxValue;
        double lineBand = minLineDy + Math.Max(0.008, closestHeight * 1.5);
        for (int i = 0; i < count; i++)
        {
            PdfNormalizedRect box = CharBoxes[i];
            if (box.IsEmpty) continue;
            double dy = normY < box.Top ? box.Top - normY : (normY > box.Bottom ? normY - box.Bottom : 0);
            if (dy > lineBand) continue;
            double dx = normX < box.Left ? box.Left - normX : (normX > box.Right ? normX - box.Right : 0);
            double score = dy * 4.0 + dx;
            if (score < bestScore)
            {
                bestScore = score;
                bestOverall = i;
            }
        }
        return bestOverall >= 0 ? bestOverall : firstVisible;
    }

    public (int Start, int End) GetWordRangeAt(int charIndex)
    {
        if (Codepoints.Length == 0) return (0, -1);
        charIndex = Math.Clamp(charIndex, 0, Codepoints.Length - 1);

        CharCategory targetCat = ClassifyCodepoint(Codepoints[charIndex]);
        if (targetCat == CharCategory.Whitespace)
            return (charIndex, charIndex);

        int start = charIndex;
        int end = charIndex;
        int maxRun = targetCat == CharCategory.CjkChar ? 8 : 128;

        while (start > 0 && (end - start + 1) < maxRun)
        {
            int prevIdx = start - 1;
            int prevCp = Codepoints[prevIdx];
            if (ClassifyCodepoint(prevCp) == targetCat)
            {
                start = prevIdx;
            }
            else if (targetCat == CharCategory.AsciiWord && prevCp == '-' && start > 1 &&
                     ClassifyCodepoint(Codepoints[start - 2]) == CharCategory.AsciiWord)
            {
                start -= 2;
            }
            else
            {
                break;
            }
        }

        while (end + 1 < Codepoints.Length && (end - start + 1) < maxRun)
        {
            int nextIdx = end + 1;
            int nextCp = Codepoints[nextIdx];
            if (ClassifyCodepoint(nextCp) == targetCat)
            {
                end = nextIdx;
            }
            else if (targetCat == CharCategory.AsciiWord && nextCp == '-' && end + 2 < Codepoints.Length &&
                     ClassifyCodepoint(Codepoints[end + 2]) == CharCategory.AsciiWord)
            {
                end += 2;
            }
            else
            {
                break;
            }
        }

        return (start, end);
    }

    public List<PdfNormalizedRect> GetSelectionRects(int startChar, int endChar)
    {
        var rects = new List<PdfNormalizedRect>();
        if (CharBoxes.Length == 0) return rects;

        int min = Math.Clamp(Math.Min(startChar, endChar), 0, CharBoxes.Length - 1);
        int max = Math.Clamp(Math.Max(startChar, endChar), 0, CharBoxes.Length - 1);

        PdfNormalizedRect current = default;
        bool hasCurrent = false;

        for (int i = min; i <= max; i++)
        {
            PdfNormalizedRect box = CharBoxes[i];
            if (box.IsEmpty) continue;

            if (!hasCurrent)
            {
                current = box;
                hasCurrent = true;
                continue;
            }

            float lineH = Math.Max(box.Height, current.Height);
            bool sameLine = Math.Abs(box.CenterY - current.CenterY) <= lineH * 0.58f &&
                            box.Left >= current.Left - current.Height * 0.6f &&
                            box.Left <= current.Right + lineH * 2.6f;

            if (sameLine)
            {
                current = PdfNormalizedRect.Union(current, box);
            }
            else
            {
                rects.Add(current);
                current = box;
            }
        }

        if (hasCurrent)
            rects.Add(current);

        return rects;
    }

    public string ExtractText(int startChar, int endChar)
    {
        if (Codepoints.Length == 0) return string.Empty;

        int min = Math.Clamp(Math.Min(startChar, endChar), 0, Codepoints.Length - 1);
        int max = Math.Clamp(Math.Max(startChar, endChar), 0, Codepoints.Length - 1);

        var sb = new StringBuilder(max - min + 16);
        bool sawWhitespaceOrBreak = false;
        PdfNormalizedRect prevVisibleBox = default;
        bool hasPrevVisibleBox = false;

        for (int i = min; i <= max; i++)
        {
            int cp = Codepoints[i];
            if (cp == 0) continue;

            if (cp == '\r')
            {
                if (i + 1 <= max && Codepoints[i + 1] == '\n')
                    i++;
                TrimLineTrailingSpaces(sb);
                sb.Append('\n');
                sawWhitespaceOrBreak = true;
                continue;
            }

            if (cp == '\n')
            {
                TrimLineTrailingSpaces(sb);
                sb.Append('\n');
                sawWhitespaceOrBreak = true;
                continue;
            }

            if (cp == ' ' || cp == '\t' || cp == 0xA0)
            {
                if (sb.Length > 0 && sb[^1] is not (' ' or '\n'))
                    sb.Append(' ');
                sawWhitespaceOrBreak = true;
                continue;
            }

            // Skip private-use area noise when unmapped
            if (cp is >= 0xE000 and <= 0xF8FF)
                continue;

            PdfNormalizedRect box = i < CharBoxes.Length ? CharBoxes[i] : default;
            if (!sawWhitespaceOrBreak && hasPrevVisibleBox && !box.IsEmpty)
            {
                float maxH = Math.Max(box.Height, prevVisibleBox.Height);
                if (Math.Abs(box.CenterY - prevVisibleBox.CenterY) > maxH * 0.85f)
                {
                    TrimLineTrailingSpaces(sb);
                    if (sb.Length > 0 && sb[^1] != '\n')
                        sb.Append('\n');
                }
            }

            if (Rune.TryCreate(cp, out Rune rune))
                sb.Append(rune.ToString());
            else if (cp is >= 0 and <= char.MaxValue)
                sb.Append((char)cp);

            if (!box.IsEmpty)
            {
                prevVisibleBox = box;
                hasPrevVisibleBox = true;
            }
            sawWhitespaceOrBreak = false;
        }

        TrimLineTrailingSpaces(sb);
        return sb.ToString();
    }

    public string ExtractAllText()
        => Codepoints.Length > 0 ? ExtractText(0, Codepoints.Length - 1) : string.Empty;

    private static void TrimLineTrailingSpaces(StringBuilder sb)
    {
        while (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;
    }

    private static CharCategory ClassifyCodepoint(int cp)
    {
        if (cp <= 0x20 || cp == 0xA0 || (Rune.TryCreate(cp, out Rune r) && Rune.IsWhiteSpace(r)))
            return CharCategory.Whitespace;
        if (cp == '_')
            return CharCategory.AsciiWord;
        if (Rune.IsLetterOrDigit(r))
            return cp >= 0x2E80 ? CharCategory.CjkChar : CharCategory.AsciiWord;
        return CharCategory.Punctuation;
    }
}

/// <summary>One full-text search hit returned by <see cref="PdfiumDocument.SearchDocument"/>.</summary>
public sealed class PdfSearchMatch
{
    public int MatchIndex { get; init; }
    public int PageIndex { get; init; }
    public int CharIndex { get; init; }
    public int CharCount { get; init; }
    public string Snippet { get; init; } = string.Empty;
    public string SnippetPrefix { get; init; } = string.Empty;
    public string SnippetMatch { get; init; } = string.Empty;
    public string SnippetSuffix { get; init; } = string.Empty;
    public float NormalizedTop { get; init; }
    public PdfNormalizedRect Bounds { get; init; }
    public IReadOnlyList<PdfNormalizedRect> Rects { get; init; } = Array.Empty<PdfNormalizedRect>();
    public string PageLabel => $"第 {PageIndex + 1} 页";
    public string MatchNumberLabel => $"#{MatchIndex + 1}";
}

/// <summary>Geometry of one PDF page, already oriented (page /Rotate applied).</summary>
public sealed class PdfPageInfo
{
    public int Index { get; init; }
    public float WidthPoints { get; init; }
    public float HeightPoints { get; init; }
    public int Rotation { get; init; }
    public double AspectRatio =>
        float.IsFinite(WidthPoints) && float.IsFinite(HeightPoints) && WidthPoints > 0 && HeightPoints > 0
            ? (double)HeightPoints / WidthPoints
            : (792.0 / 612.0);
}

/// <summary>BGRA8 pixel buffer rented from <see cref="ArrayPool{T}.Shared"/>.</summary>
public sealed class PooledPageBitmap : IDisposable
{
    private byte[]? _buffer;

    public PooledPageBitmap(byte[] buffer, int byteLength, int pixelWidth, int pixelHeight)
    {
        _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
        ByteLength = byteLength;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
    }

    public int ByteLength { get; }
    public int PixelWidth { get; }
    public int PixelHeight { get; }

    public byte[] Buffer =>
        _buffer ?? throw new ObjectDisposedException(nameof(PooledPageBitmap));

    public void Dispose()
    {
        byte[]? buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is not null)
            ArrayPool<byte>.Shared.Return(buffer);
    }
}

/// <summary>Where a document's outline came from.</summary>
public enum PdfOutlineSource
{
    None = 0,
    Bookmarks = 1,
    NamedDestinations = 2,
    TableOfContents = 3,
    Headings = 4
}

/// <summary>A node of the PDF outline (bookmark tree).</summary>
public sealed class PdfOutlineNode
{
    public string Title { get; init; } = string.Empty;
    public int PageIndex { get; set; } = -1;
    public float? Top { get; set; }
    public List<PdfOutlineNode> Children { get; } = new();
    public string PageDisplay => PageIndex >= 0 ? $"{PageIndex + 1}" : string.Empty;
}

public sealed class PdfiumException : Exception
{
    public int ErrorCode { get; }

    public PdfiumException(string message, int errorCode) : base(message)
    {
        ErrorCode = errorCode;
    }
}
