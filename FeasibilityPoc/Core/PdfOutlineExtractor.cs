using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace FeasibilityPoc.Core;

/// <summary>
/// Extracts a best-effort document outline for PDFs (especially LaTeX PDFs) that
/// lack native PDF <c>/Outlines</c> bookmarks, using a 3-tier fallback pipeline:
/// 1) <c>hyperref</c> structural Named Destinations,
/// 2) printed Table of Contents parsing + Arabic page offset calibration,
/// 3) typographic &amp; structural heading / Beamer slide-title extraction.
/// </summary>
internal static partial class PdfOutlineExtractor
{
    private const int FlagFixedPitch = 0x01;
    private const int FlagForceBold = 0x40000;

    internal static (List<PdfOutlineNode> Roots, int NodeCount, PdfOutlineSource Source) ExtractFallbackOutline(
        IntPtr document,
        IReadOnlyList<PdfPageInfo> pages)
    {
        if (document == IntPtr.Zero || pages.Count == 0)
            return (new List<PdfOutlineNode>(), 0, PdfOutlineSource.None);

        var named = TryExtractFromNamedDests(document, pages);
        if (named is not null && named.Count > 0)
        {
            var tree = BuildHierarchy(named);
            int count = CountNodes(tree);
            BackfillParentTargets(tree);
            return (tree, count, PdfOutlineSource.NamedDestinations);
        }

        if (!IsLandscapeSlideDeck(pages))
        {
            var toc = TryExtractFromPrintedToc(document, pages);
            if (toc is not null && toc.Count > 0)
            {
                var tree = BuildHierarchy(toc);
                int count = CountNodes(tree);
                BackfillParentTargets(tree);
                return (tree, count, PdfOutlineSource.TableOfContents);
            }
        }

        var headings = TryExtractFromTypography(document, pages);
        if (headings is not null && headings.Count > 0)
        {
            var tree = BuildHierarchy(headings);
            int count = CountNodes(tree);
            BackfillParentTargets(tree);
            return (tree, count, PdfOutlineSource.Headings);
        }

        return (new List<PdfOutlineNode>(), 0, PdfOutlineSource.None);
    }

    /// <summary>
    /// Ensures grouping bookmarks with <see cref="PdfOutlineNode.PageIndex"/> &lt; 0
    /// inherit the first reachable descendant's page and vertical target.
    /// </summary>
    internal static void BackfillParentTargets(IReadOnlyList<PdfOutlineNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Children.Count > 0)
                BackfillParentTargets(node.Children);

            if (node.PageIndex < 0 && node.Children.Count > 0)
            {
                foreach (var child in node.Children)
                {
                    if (child.PageIndex >= 0)
                    {
                        node.PageIndex = child.PageIndex;
                        node.Top = child.Top;
                        break;
                    }
                }
            }
        }
    }

    #region Tier 1: Named Destinations

    private static List<FlatOutlineItem>? TryExtractFromNamedDests(
        IntPtr document,
        IReadOnlyList<PdfPageInfo> pages)
    {
        uint total = FPDF_CountNamedDests(document);
        if (total == 0)
            return null;

        int inspectLimit = (int)Math.Min(total, 50_000u);
        var rawDests = new List<(int Level, int PageIndex, float? Top, int Order, string DestName)>();

        IntPtr nameBuf = IntPtr.Zero;
        int nameBufBytes = 0;
        try
        {
            for (int i = 0; i < inspectLimit; i++)
            {
                int needed = 0;
                FPDF_GetNamedDest(document, i, IntPtr.Zero, ref needed);
                if (needed <= 2)
                    continue;

                if (needed > nameBufBytes)
                {
                    if (nameBuf != IntPtr.Zero)
                        Marshal.FreeHGlobal(nameBuf);
                    nameBufBytes = Math.Max(needed, 256);
                    nameBuf = Marshal.AllocHGlobal(nameBufBytes);
                }

                int bufLen = nameBufBytes;
                IntPtr dest = FPDF_GetNamedDest(document, i, nameBuf, ref bufLen);
                if (dest == IntPtr.Zero)
                    continue;

                string? destName = Marshal.PtrToStringUni(nameBuf);
                if (string.IsNullOrWhiteSpace(destName))
                    continue;

                int? level = ClassifyNamedDestLevel(destName);
                if (level is null)
                    continue;

                int pageIndex = FPDFDest_GetDestPageIndex(document, dest);
                if (pageIndex < 0 || pageIndex >= pages.Count)
                    continue;

                float? top = null;
                if (FPDFDest_GetLocationInPage(dest, out _, out int hasY, out _, out _, out float y, out _) != 0 && hasY != 0)
                    top = y;

                rawDests.Add((level.Value, pageIndex, top, i, destName));
            }
        }
        finally
        {
            if (nameBuf != IntPtr.Zero)
                Marshal.FreeHGlobal(nameBuf);
        }

        if (rawDests.Count < 2)
            return null;

        // Sort strictly in document reading order: page ascending, Y descending (top of page first).
        rawDests.Sort((a, b) =>
        {
            int cmp = a.PageIndex.CompareTo(b.PageIndex);
            if (cmp != 0) return cmp;
            float ay = a.Top ?? pages[a.PageIndex].HeightPoints;
            float by = b.Top ?? pages[b.PageIndex].HeightPoints;
            cmp = by.CompareTo(ay);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        var pageLineCache = new Dictionary<int, List<PageLine>>();
        var items = new List<FlatOutlineItem>(rawDests.Count);
        var seenPageY = new HashSet<(int Page, int RoundedY, string Title)>();

        foreach (var d in rawDests)
        {
            if (!pageLineCache.TryGetValue(d.PageIndex, out var lines))
            {
                var info = pages[d.PageIndex];
                lines = ExtractPageLines(document, d.PageIndex, info.WidthPoints, info.HeightPoints);
                pageLineCache[d.PageIndex] = lines;
            }

            string? title = ResolveDestHeadingTitle(lines, d.Top, d.DestName, pages[d.PageIndex].HeightPoints);
            if (string.IsNullOrWhiteSpace(title))
                continue;

            int roundedY = (int)Math.Round(d.Top ?? pages[d.PageIndex].HeightPoints);
            if (!seenPageY.Add((d.PageIndex, roundedY, title)))
                continue;

            items.Add(new FlatOutlineItem(title, d.Level, d.PageIndex, d.Top));
        }

        if (items.Count < 2)
            return null;

        return items;
    }

    private static int? ClassifyNamedDestLevel(string destName)
    {
        if (destName.StartsWith("part.", StringComparison.OrdinalIgnoreCase) ||
            destName.StartsWith("part*.", StringComparison.OrdinalIgnoreCase))
            return 0;

        if (destName.StartsWith("chapter.", StringComparison.OrdinalIgnoreCase) ||
            destName.StartsWith("chapter*.", StringComparison.OrdinalIgnoreCase) ||
            destName.StartsWith("appendix.", StringComparison.OrdinalIgnoreCase))
            return 1;

        if (destName.StartsWith("section.", StringComparison.OrdinalIgnoreCase) ||
            destName.StartsWith("section*.", StringComparison.OrdinalIgnoreCase))
            return 2;

        if (destName.StartsWith("subsection.", StringComparison.OrdinalIgnoreCase) ||
            destName.StartsWith("subsection*.", StringComparison.OrdinalIgnoreCase))
            return 3;

        if (destName.StartsWith("subsubsection.", StringComparison.OrdinalIgnoreCase) ||
            destName.StartsWith("subsubsection*.", StringComparison.OrdinalIgnoreCase))
            return 4;

        if (destName.StartsWith("paragraph.", StringComparison.OrdinalIgnoreCase) ||
            destName.StartsWith("paragraph*.", StringComparison.OrdinalIgnoreCase))
            return 5;

        return null;
    }

    private static string? ResolveDestHeadingTitle(
        List<PageLine> lines,
        float? targetY,
        string destName,
        float pageHeight)
    {
        if (lines.Count == 0)
            return null;

        // Extract optional trailing number token from destName (e.g. "section.1.2" -> "1.2").
        string? destNumber = null;
        int dot = destName.IndexOf('.');
        if (dot >= 0 && dot + 1 < destName.Length && !destName.Contains('*'))
        {
            string suffix = destName[(dot + 1)..];
            if (suffix.Length <= 16 && char.IsDigit(suffix[0]))
                destNumber = suffix;
        }

        float y = targetY ?? pageHeight;

        PageLine? best = null;
        float bestScore = float.NegativeInfinity;

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Text.Length < 2 || IsGarbledOrMathSymbolNoise(line.Text))
                continue;

            // hyperref usually places the target slightly above the baseline (line.TopY <= y + 10).
            float deltaBelow = y - line.BaseY;
            if (deltaBelow < -18f || deltaBelow > 60f)
                continue;

            float score = 0f;
            // Closer vertical match gets higher score; slightly below targetY is preferred over slightly above.
            score -= deltaBelow >= -4f ? Math.Abs(deltaBelow) : Math.Abs(deltaBelow) * 2.5f;

            if (line.StartsBold || line.MostlyBold)
                score += 18f;
            if (destNumber is not null &&
                (line.Text.StartsWith(destNumber + " ", StringComparison.Ordinal) ||
                 line.Text.StartsWith(destNumber + ".", StringComparison.Ordinal)))
                score += 30f;

            if (LooksLikeProseSentence(line.Text) && !line.StartsBold)
                score -= 25f;

            if (score > bestScore)
            {
                bestScore = score;
                best = line;
            }
        }

        if (best is null)
            return null;

        string title = best.Text;
        // Handle a 2-line wrapped section title when the second line has very similar styling immediately below.
        int idx = lines.IndexOf(best);
        if (idx >= 0 && idx + 1 < lines.Count)
        {
            var next = lines[idx + 1];
            float gap = best.BaseY - next.BaseY;
            if (gap > 0 && gap < best.FontSize * 1.65f &&
                Math.Abs(next.FontSize - best.FontSize) <= 1.2f &&
                next.StartsBold == best.StartsBold &&
                !LooksLikeNumberedHeadingStart(next.Text) &&
                title.Length + 1 + next.Text.Length <= 110 &&
                !LooksLikeProseSentence(title))
            {
                title = $"{title} {next.Text}";
            }
        }

        return CleanHeadingTitle(title);
    }

    #endregion

    #region Tier 2: Printed Table of Contents

    private sealed record RawTocEntry(
        string Title,
        string PageToken,
        int? ArabicPage,
        int? RomanPage,
        bool IsBold,
        float FontSize,
        float IndentLeft,
        int TocPageIndex);

    private static List<FlatOutlineItem>? TryExtractFromPrintedToc(
        IntPtr document,
        IReadOnlyList<PdfPageInfo> pages)
    {
        int scanLimit = Math.Min(pages.Count, 30);
        var entries = new List<RawTocEntry>();
        bool insideToc = false;
        int tocStartPage = -1;
        int tocEndPage = -1;
        int nonTocStreak = 0;

        for (int p = 0; p < scanLimit; p++)
        {
            var info = pages[p];
            var lines = ExtractPageLines(document, p, info.WidthPoints, info.HeightPoints);
            if (lines.Count == 0)
            {
                if (insideToc && ++nonTocStreak >= 2) break;
                continue;
            }

            bool hasTocHeader = HasPrintedTocHeader(lines);
            var pageEntries = ParseTocEntriesFromLines(lines, p);

            if (!insideToc)
            {
                if (hasTocHeader && pageEntries.Count >= 2)
                {
                    insideToc = true;
                    tocStartPage = p;
                    tocEndPage = p;
                    entries.AddRange(pageEntries);
                    nonTocStreak = 0;
                }
                else if (pageEntries.Count >= 5 && HasPlausibleTocPageProgression(pageEntries))
                {
                    insideToc = true;
                    tocStartPage = p;
                    tocEndPage = p;
                    entries.AddRange(pageEntries);
                    nonTocStreak = 0;
                }
            }
            else
            {
                if (pageEntries.Count >= 2)
                {
                    tocEndPage = p;
                    entries.AddRange(pageEntries);
                    nonTocStreak = 0;
                }
                else if (hasTocHeader || pageEntries.Count == 1)
                {
                    nonTocStreak++;
                }
                else
                {
                    break;
                }

                if (nonTocStreak >= 2)
                    break;
            }
        }

        if (entries.Count < 4)
            return null;

        int arabicCount = entries.Count(e => e.ArabicPage is not null);
        if (arabicCount < 3)
            return null;

        int? arabicOffset = CalibrateArabicTocOffset(document, pages, entries, tocStartPage, tocEndPage);
        if (arabicOffset is null)
            return null;

        int? romanOffset = CalibrateRomanTocOffset(document, pages, entries, tocEndPage, arabicOffset.Value);

        float minIndent = entries.Min(e => e.IndentLeft);
        var result = new List<FlatOutlineItem>(entries.Count);

        foreach (var e in entries)
        {
            int targetPage = -1;
            if (e.ArabicPage is int a)
            {
                int candidate = (a - 1) + arabicOffset.Value;
                if (candidate >= 0 && candidate < pages.Count)
                    targetPage = candidate;
            }
            else if (e.RomanPage is int r && romanOffset is int rOff)
            {
                int candidate = (r - 1) + rOff;
                if (candidate >= 0 && candidate < pages.Count)
                    targetPage = candidate;
            }

            if (targetPage < 0)
                continue;

            int level = InferTocEntryLevel(e.Title, e.IsBold, e.IndentLeft - minIndent);
            result.Add(new FlatOutlineItem(CleanHeadingTitle(e.Title), level, targetPage, null));
        }

        return result.Count >= 3 ? result : null;
    }

    private static bool HasPrintedTocHeader(List<PageLine> lines)
    {
        int checkCount = Math.Min(lines.Count, 8);
        for (int i = 0; i < checkCount; i++)
        {
            string t = lines[i].Text.Trim();
            if (t.Equals("Contents", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("Table of Contents", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("Brief Contents", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("Detailed Contents", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("目录", StringComparison.Ordinal) ||
                t.Equals("目 录", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static List<RawTocEntry> ParseTocEntriesFromLines(List<PageLine> lines, int pageIndex)
    {
        var entries = new List<RawTocEntry>();
        string? pendingTitlePrefix = null;
        bool pendingBold = false;
        float pendingFontSize = 0f;
        float pendingLeft = 0f;

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            string text = line.Text.Trim();
            if (text.Length < 2)
                continue;

            // Skip page headers/footers on TOC pages (standalone "Contents", standalone Roman/Arabic page number).
            if (i <= 1 || i >= lines.Count - 2)
            {
                if (text.Equals("Contents", StringComparison.OrdinalIgnoreCase) ||
                    text.Equals("Table of Contents", StringComparison.OrdinalIgnoreCase) ||
                    text.Equals("目录", StringComparison.Ordinal) ||
                    text.Equals("目 录", StringComparison.Ordinal) ||
                    IsPurePageToken(text))
                {
                    pendingTitlePrefix = null;
                    continue;
                }
            }

            var match = TocEntryRegex().Match(text);
            if (!match.Success && line.TrailingTokenGap >= Math.Max(8f, line.FontSize * 0.85f))
                match = SingleSpaceTocEntryRegex().Match(text);
            if (match.Success)
            {
                string titlePart = CleanTocDotsAndPadding(match.Groups["title"].Value);
                string pageToken = match.Groups["page"].Value;

                if (titlePart.Length == 0 || LooksLikeYearOrDecimal(titlePart, pageToken))
                {
                    pendingTitlePrefix = null;
                    continue;
                }

                if (pendingTitlePrefix is not null)
                {
                    titlePart = $"{pendingTitlePrefix} {titlePart}".Trim();
                    pendingTitlePrefix = null;
                }

                if (titlePart.Length < 2 || titlePart.Length > 150 || IsGarbledOrMathSymbolNoise(titlePart))
                    continue;

                if (titlePart.Equals("Contents", StringComparison.OrdinalIgnoreCase) ||
                    titlePart.Equals("Table of Contents", StringComparison.OrdinalIgnoreCase) ||
                    titlePart.Equals("Brief Contents", StringComparison.OrdinalIgnoreCase) ||
                    titlePart.Equals("Detailed Contents", StringComparison.OrdinalIgnoreCase) ||
                    titlePart.Equals("目录", StringComparison.Ordinal) ||
                    titlePart.Equals("目 录", StringComparison.Ordinal))
                    continue;

                int? arabic = int.TryParse(pageToken, NumberStyles.None, CultureInfo.InvariantCulture, out int num) && num is >= 1 and <= 9999
                    ? num
                    : null;
                int? roman = arabic is null ? ParseRomanNumeral(pageToken) : null;

                if (arabic is null && roman is null)
                    continue;

                entries.Add(new RawTocEntry(
                    titlePart,
                    pageToken,
                    arabic,
                    roman,
                    pendingBold || line.StartsBold,
                    pendingFontSize > 0 ? pendingFontSize : line.FontSize,
                    pendingLeft > 0 ? Math.Min(pendingLeft, line.Left) : line.Left,
                    pageIndex));

                pendingBold = false;
                pendingFontSize = 0f;
                pendingLeft = 0f;
            }
            else
            {
                // Possible wrapped first line of a 2-line TOC entry (e.g. long chapter/section title).
                if (i + 1 < lines.Count &&
                    lines[i + 1].BaseY < line.BaseY &&
                    line.BaseY - lines[i + 1].BaseY < line.FontSize * 1.9f &&
                    (TocEntryRegex().IsMatch(lines[i + 1].Text.Trim()) ||
                     (lines[i + 1].TrailingTokenGap >= Math.Max(8f, lines[i + 1].FontSize * 0.85f) &&
                      SingleSpaceTocEntryRegex().IsMatch(lines[i + 1].Text.Trim()))) &&
                    text.Length <= 90)
                {
                    pendingTitlePrefix = text;
                    pendingBold = line.StartsBold;
                    pendingFontSize = line.FontSize;
                    pendingLeft = line.Left;
                }
                else
                {
                    pendingTitlePrefix = null;
                    pendingBold = false;
                    pendingFontSize = 0f;
                    pendingLeft = 0f;
                }
            }
        }

        return entries;
    }

    private static int? CalibrateArabicTocOffset(
        IntPtr document,
        IReadOnlyList<PdfPageInfo> pages,
        List<RawTocEntry> entries,
        int tocStartPage,
        int tocEndPage)
    {
        var arabicEntries = entries
            .Where(e => e.ArabicPage is int p && p >= 1 && p <= pages.Count)
            .ToList();

        if (arabicEntries.Count == 0)
            return null;

        int maxArabic = arabicEntries.Max(e => e.ArabicPage!.Value);
        int maxPossibleOffset = pages.Count - maxArabic;
        int minPossibleOffset = Math.Max(-10, tocEndPage + 1 - arabicEntries[0].ArabicPage!.Value);
        if (minPossibleOffset > maxPossibleOffset)
            minPossibleOffset = -10;

        var candidateOffsets = new HashSet<int>();

        // 1. Check PDF PageLabels first if defined.
        for (int p = Math.Max(0, tocEndPage); p < pages.Count; p++)
        {
            string? label = ReadPageLabel(document, p);
            if (int.TryParse(label, NumberStyles.None, CultureInfo.InvariantCulture, out int labelNum) && labelNum == 1)
            {
                candidateOffsets.Add(p);
                break;
            }
        }

        // 2. Scan right after TOC end page to locate the first Arabic chapter/section or page "1".
        var anchorEntry = arabicEntries.FirstOrDefault(e => e.ArabicPage >= 1 && StripLeadingNumbering(e.Title).Length >= 4)
                          ?? arabicEntries[0];
        string anchorTitle = NormalizeForMatch(StripLeadingNumbering(anchorEntry.Title));
        int searchStart = Math.Max(0, tocEndPage + 1 - (anchorEntry.ArabicPage!.Value - 1));
        int phase1End = Math.Min(pages.Count - 1, searchStart + 35);
        int phase2End = Math.Min(pages.Count - 1, searchStart + 70);
        var cache = new Dictionary<int, List<PageLine>>();

        bool ScanAnchorWindow(int fromPage, int toPage)
        {
            int? earlyStopPage = null;
            for (int p = fromPage; p <= toPage; p++)
            {
                var info = pages[p];
                if (!cache.TryGetValue(p, out var lines))
                {
                    lines = ExtractPageLines(document, p, info.WidthPoints, info.HeightPoints);
                    cache[p] = lines;
                }
                if (lines.Count == 0)
                    continue;

                int impliedOffset = p - (anchorEntry.ArabicPage!.Value - 1);
                if (impliedOffset < minPossibleOffset || impliedOffset > maxPossibleOffset)
                    continue;

                bool matchedHeading = anchorTitle.Length >= 4 && lines.Any(l =>
                {
                    if (l.Text.Length > anchorEntry.Title.Length + 24)
                        return false;
                    if (!l.StartsBold && !l.MostlyBold && l.FontSize < 12.5f)
                        return false;
                    string norm = NormalizeForMatch(l.Text);
                    return norm.Length >= 4 && (norm.Contains(anchorTitle, StringComparison.Ordinal) ||
                                                anchorTitle.Contains(norm, StringComparison.Ordinal));
                });

                if (matchedHeading)
                {
                    candidateOffsets.Add(impliedOffset);
                    earlyStopPage ??= Math.Min(toPage, p + 2);
                }

                // Also record implied offset where header/footer shows "1" for page 1.
                if (p >= tocEndPage && p <= tocEndPage + 60 && PageHasEdgeNumber(lines, 1))
                    candidateOffsets.Add(p);

                if (earlyStopPage is int stop && p >= stop)
                    return true;
            }
            return earlyStopPage is not null;
        }

        if (!ScanAnchorWindow(searchStart, phase1End) && candidateOffsets.Count == 0 && phase2End > phase1End)
            ScanAnchorWindow(phase1End + 1, phase2End);

        // Common defaults if nothing yet proposed.
        if (candidateOffsets.Count == 0)
        {
            candidateOffsets.Add(0);
            if (tocEndPage + 1 < pages.Count)
                candidateOffsets.Add(tocEndPage + 1);
        }

        // Sample up to 8 evenly spaced Arabic entries to score candidate offsets.
        var samples = new List<RawTocEntry>();
        int sampleTarget = Math.Min(8, arabicEntries.Count);
        for (int i = 0; i < sampleTarget; i++)
        {
            int idx = sampleTarget == 1 ? 0 : (int)Math.Round(i * (arabicEntries.Count - 1.0) / (sampleTarget - 1));
            samples.Add(arabicEntries[idx]);
        }

        int? bestOffset = null;
        int bestScore = 0;

        foreach (int offset in candidateOffsets.OrderBy(o => Math.Abs(o - (tocEndPage + 1))))
        {
            if (offset < minPossibleOffset || offset > maxPossibleOffset)
                continue;

            int score = 0;
            foreach (var sample in samples)
            {
                int targetPage = (sample.ArabicPage!.Value - 1) + offset;
                if (targetPage <= tocEndPage || targetPage >= pages.Count)
                    continue;

                if (!cache.TryGetValue(targetPage, out var lines))
                {
                    var info = pages[targetPage];
                    lines = ExtractPageLines(document, targetPage, info.WidthPoints, info.HeightPoints);
                    cache[targetPage] = lines;
                }

                string targetNorm = NormalizeForMatch(StripLeadingNumbering(sample.Title));
                bool headingHit = false;
                bool textHit = false;
                if (targetNorm.Length >= 4)
                {
                    foreach (var l in lines)
                    {
                        string norm = NormalizeForMatch(l.Text);
                        if (norm.Length < 4 || (!norm.Contains(targetNorm, StringComparison.Ordinal) &&
                                                !(norm.Length >= 8 && targetNorm.Contains(norm, StringComparison.Ordinal))))
                            continue;

                        textHit = true;
                        if (l.Text.Length <= sample.Title.Length + 28 && (l.StartsBold || l.MostlyBold || l.FontSize >= 12.5f))
                        {
                            headingHit = true;
                            break;
                        }
                    }
                }

                if (headingHit)
                    score += 4;
                else if (textHit)
                    score += 1;
                if (PageHasEdgeNumber(lines, sample.ArabicPage.Value))
                    score += 1;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestOffset = offset;
            }
        }

        if (bestOffset is not null && bestScore >= 2)
            return bestOffset;

        // If title matching had weak hits (e.g., unusual fonts), accept first valid offset inside body if page labels matched.
        return tocStartPage >= 0 && tocEndPage + 1 < pages.Count ? candidateOffsets.FirstOrDefault() : null;
    }

    private static int? CalibrateRomanTocOffset(
        IntPtr document,
        IReadOnlyList<PdfPageInfo> pages,
        List<RawTocEntry> entries,
        int tocEndPage,
        int arabicOffset)
    {
        var firstRoman = entries.FirstOrDefault(e => e.RomanPage is not null);
        if (firstRoman?.RomanPage is not int r)
            return null;

        int start = Math.Max(0, tocEndPage + 1);
        int limit = Math.Min(pages.Count - 1, Math.Max(start + 12, arabicOffset - 1));
        string targetNorm = NormalizeForMatch(StripLeadingNumbering(firstRoman.Title));
        if (targetNorm.Length < 4)
            return null;

        for (int p = start; p <= limit; p++)
        {
            var info = pages[p];
            var lines = ExtractPageLines(document, p, info.WidthPoints, info.HeightPoints);
            if (lines.Any(l =>
                    l.Text.Length <= firstRoman.Title.Length + 24 &&
                    NormalizeForMatch(l.Text).Contains(targetNorm, StringComparison.Ordinal)))
                return p - (r - 1);
        }

        return null;
    }

    private static bool PageHasEdgeNumber(List<PageLine> lines, int pageNum)
    {
        if (lines.Count == 0)
            return false;

        string target = pageNum.ToString(CultureInfo.InvariantCulture);
        int edgeCount = Math.Min(3, lines.Count);
        for (int i = 0; i < edgeCount; i++)
        {
            if (ContainsStandaloneNumberToken(lines[i].Text, target))
                return true;
        }
        for (int i = Math.Max(0, lines.Count - edgeCount); i < lines.Count; i++)
        {
            if (ContainsStandaloneNumberToken(lines[i].Text, target))
                return true;
        }
        return false;
    }

    private static bool ContainsStandaloneNumberToken(string lineText, string target)
    {
        string trimmed = lineText.Trim();
        if (trimmed == target)
            return true;

        var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return false;

        return parts[0] == target || parts[^1] == target;
    }

    private static int InferTocEntryLevel(string title, bool isBold, float indentDelta)
    {
        if (PartPrefixRegex().IsMatch(title) || RomanPartPrefixRegex().IsMatch(title))
            return 0;
        if (ChapterPrefixRegex().IsMatch(title))
            return 1;
        if (AppendixSinglePrefixRegex().IsMatch(title))
            return 1;

        var dotMatch = NumberedPrefixRegex().Match(title);
        if (dotMatch.Success)
        {
            int dots = dotMatch.Groups["num"].Value.Count(c => c == '.');
            // "1 ..." -> level 1, "1.1 ..." -> level 2, "1.1.1 ..." -> level 3
            return Math.Clamp(1 + dots, 1, 5);
        }

        if (isBold && indentDelta < 10f)
            return 1;
        if (indentDelta >= 22f)
            return 3;
        if (indentDelta >= 8f)
            return 2;

        return isBold ? 1 : 2;
    }

    #endregion

    #region Tier 3: Typographic & Structural Headings / Beamer Slides

    private static List<FlatOutlineItem>? TryExtractFromTypography(
        IntPtr document,
        IReadOnlyList<PdfPageInfo> pages)
    {
        if (pages.Count < 2)
            return null;

        // Fast scanned-PDF check: check up to 8 sampled pages for selectable text characters.
        int sampleCount = Math.Min(pages.Count, 8);
        int step = Math.Max(1, pages.Count / sampleCount);
        int totalChars = 0;
        int maxPageChars = 0;

        for (int p = 0; p < pages.Count; p += step)
        {
            int chars = CountPageCharsFast(document, p);
            totalChars += chars;
            if (chars > maxPageChars)
                maxPageChars = chars;
            if (p / step >= sampleCount - 1)
                break;
        }

        if (maxPageChars < 15 || totalChars < sampleCount * 15)
            return null;

        if (IsLandscapeSlideDeck(pages))
            return ExtractBeamerSlideOutline(document, pages);

        return ExtractPortraitHeadingOutline(document, pages);
    }

    private static bool IsLandscapeSlideDeck(IReadOnlyList<PdfPageInfo> pages)
        => pages.Count >= 2 &&
           pages.Count(p => p.WidthPoints > p.HeightPoints * 1.15f) * 10 >= pages.Count * 7;

    private static bool HasPlausibleTocPageProgression(List<RawTocEntry> pageEntries)
    {
        var arabicPages = pageEntries.Where(e => e.ArabicPage is not null).Select(e => e.ArabicPage!.Value).ToList();
        if (arabicPages.Count < 3)
            return false;
        if (arabicPages.Max() < 1)
            return false;

        int nonDecreasing = 0;
        for (int k = 0; k < arabicPages.Count - 1; k++)
        {
            if (arabicPages[k + 1] >= arabicPages[k])
                nonDecreasing++;
        }
        return nonDecreasing * 4 >= (arabicPages.Count - 1) * 3;
    }

    private static List<FlatOutlineItem>? ExtractBeamerSlideOutline(
        IntPtr document,
        IReadOnlyList<PdfPageInfo> pages)
    {
        var items = new List<FlatOutlineItem>();
        string? lastTitle = null;

        for (int p = 0; p < pages.Count; p++)
        {
            var info = pages[p];
            var lines = ExtractPageLines(document, p, info.WidthPoints, info.HeightPoints);
            if (lines.Count == 0)
                continue;

            // On slides > 0, restrict to the top frame-title band BEFORE computing maxSz so large
            // mid-slide symbols (e.g. a 27.9pt '=>' arrow) do not skew frame-title detection.
            IEnumerable<PageLine> band = p == 0
                ? lines.Where(l => l.BaseY >= info.HeightPoints * 0.35f)
                : lines.Where(l => l.BaseY >= info.HeightPoints * 0.68f);

            var candidates = band
                .Where(l => l.Text.Length >= 2 &&
                            l.FontSize >= 9.5f &&
                            !IsPurePageToken(l.Text) &&
                            !IsGarbledOrMathSymbolNoise(l.Text) &&
                            ContainsLettersOrCjk(l.Text))
                .ToList();

            if (candidates.Count == 0 && p > 0 && lines.Count <= 6)
            {
                candidates = lines
                    .Where(l => l.BaseY >= info.HeightPoints * 0.35f &&
                                l.FontSize >= 16.0f &&
                                l.Text.Length >= 2 &&
                                !IsPurePageToken(l.Text) &&
                                !IsGarbledOrMathSymbolNoise(l.Text) &&
                                ContainsLettersOrCjk(l.Text))
                    .ToList();
            }

            if (candidates.Count == 0)
                continue;

            float maxSz = candidates.Max(c => c.FontSize);
            var titleLines = candidates
                .Where(c => c.FontSize >= maxSz * 0.85f &&
                            (c.StartsBold || c.FontSize >= 12.0f || p == 0))
                .OrderByDescending(c => c.BaseY)
                .Take(2)
                .ToList();

            if (titleLines.Count == 0)
                titleLines = candidates.Where(c => c.FontSize >= maxSz * 0.92f).Take(1).ToList();

            if (titleLines.Count == 0)
                continue;

            string title;
            if (titleLines.Count == 2 &&
                Math.Abs(titleLines[0].FontSize - titleLines[1].FontSize) <= 1.5f &&
                titleLines[0].BaseY - titleLines[1].BaseY < titleLines[0].FontSize * 1.75f &&
                titleLines[0].Text.Length + titleLines[1].Text.Length < 100)
            {
                title = CleanHeadingTitle($"{titleLines[0].Text} {titleLines[1].Text}");
            }
            else
            {
                title = CleanHeadingTitle(titleLines[0].Text);
            }

            if (title.Length < 2 || string.Equals(title, lastTitle, StringComparison.OrdinalIgnoreCase))
                continue;

            lastTitle = title;
            items.Add(new FlatOutlineItem(title, 0, p, titleLines[0].TopY));
        }

        return items.Count >= 1 ? items : null;
    }

    private sealed record HeadingCandidate(
        string Text,
        int PageIndex,
        float TopY,
        float FontSize,
        bool StartsBold,
        bool HasPrefixNumber,
        int? ExplicitLevel);

    private static List<FlatOutlineItem>? ExtractPortraitHeadingOutline(
        IntPtr document,
        IReadOnlyList<PdfPageInfo> pages)
    {
        // Cap per-page line extraction for huge un-TOC'd documents so open latency stays bounded.
        int maxPages = Math.Min(pages.Count, 250);
        var allPageLines = new List<List<PageLine>>(maxPages);
        var sizeHistogram = new Dictionary<int, int>();
        var edgeRepeatCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        for (int p = 0; p < maxPages; p++)
        {
            var info = pages[p];
            var lines = ExtractPageLines(document, p, info.WidthPoints, info.HeightPoints);
            allPageLines.Add(lines);

            var pageEdgeSeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in lines)
            {
                if (line.VisibleCharCount == 0 || line.FontSize <= 1f)
                    continue;

                int halfPt = (int)Math.Round(line.FontSize * 2f);
                sizeHistogram[halfPt] = sizeHistogram.GetValueOrDefault(halfPt) + line.VisibleCharCount;

                if (line.BaseY > info.HeightPoints * 0.89f || line.BaseY < info.HeightPoints * 0.11f)
                {
                    string sig = DigitMaskRegex().Replace(line.Text.Trim(), "#");
                    if (sig.Length >= 2 && pageEdgeSeen.Add(sig))
                        edgeRepeatCounts[sig] = edgeRepeatCounts.GetValueOrDefault(sig) + 1;
                }
            }
        }

        if (sizeHistogram.Count == 0)
            return null;

        int bodyHalfPt = sizeHistogram.OrderByDescending(kv => kv.Value).First().Key;
        float bodySize = bodyHalfPt / 2f;
        int repeatThreshold = Math.Max(3, maxPages / 3);

        var candidates = new List<HeadingCandidate>();

        for (int p = 0; p < allPageLines.Count; p++)
        {
            var info = pages[p];
            var lines = allPageLines[p];
            if (lines.Count == 0)
                continue;

            // Detect multi-column table rows (2+ short distinct segments sharing the same BaseY).
            var tableRowYs = DetectTableRowYs(lines, info.WidthPoints);

            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                string text = line.Text.Trim();
                if (text.Length < 2 || text.Length > 105)
                    continue;

                if (!ContainsLettersOrCjk(text) || IsGarbledOrMathSymbolNoise(text))
                    continue;

                // Skip repeating page headers/footers.
                if (line.BaseY > info.HeightPoints * 0.89f || line.BaseY < info.HeightPoints * 0.11f)
                {
                    string sig = DigitMaskRegex().Replace(text, "#");
                    if (edgeRepeatCounts.TryGetValue(sig, out int reps) && reps >= repeatThreshold)
                        continue;
                }

                // Skip standalone page numbers or table-of-contents lines.
                if (IsPurePageToken(text) || TocEntryRegex().IsMatch(text))
                    continue;

                // Skip pure monospace code lines unless it's a numbered bold section heading (e.g. "3.1 \texttt{shellescape}").
                if (line.IsAllMono && !(line.StartsBold && LooksLikeNumberedHeadingStart(text)))
                    continue;

                // Skip figure/table captions.
                if (CaptionRegex().IsMatch(text))
                    continue;

                // Skip table rows sharing Y with another column/cell on the same row.
                if (IsNearAny(line.BaseY, tableRowYs, 3.5f))
                    continue;

                bool hasNumberPrefix = LooksLikeNumberedHeadingStart(text);

                // Reject lines with large horizontal gaps (table rows), allowing one gap after a numbering prefix.
                if (line.MaxHorizontalGap > Math.Max(line.FontSize * 2.0f, 18f))
                {
                    if (!hasNumberPrefix || line.SecondMaxHorizontalGap > Math.Max(line.FontSize * 2.0f, 18f))
                        continue;
                }

                // Reject numeric-heavy data/table lines without a heading number prefix.
                if (!hasNumberPrefix && IsNumericHeavyLine(text))
                    continue;

                // Reject sentence tails / mid-sentence phrases.
                if (IsMidSentenceOrSentenceFragment(text, hasNumberPrefix))
                    continue;

                bool clearlyLarger = line.FontSize >= bodySize * 1.13f;
                bool boldStandalone = line.StartsBold && line.MostlyBold && line.FontSize >= bodySize * 0.96f;
                bool numberedBold = line.StartsBold && hasNumberPrefix && line.FontSize >= bodySize * 0.96f;

                if (!clearlyLarger && !boldStandalone && !numberedBold)
                    continue;

                // For same-size bold headings (not numbered and not larger than body), require vertical separation
                // or standalone short title so inline bold emphasis in paragraphs is not promoted.
                if (!clearlyLarger && !hasNumberPrefix)
                {
                    bool isolatedAbove = i == 0 || (lines[i - 1].BaseY - line.BaseY) >= line.FontSize * 1.35f;
                    bool followedByBody = i + 1 < lines.Count && !lines[i + 1].StartsBold;
                    if (!isolatedAbove && !followedByBody)
                        continue;
                    if (text.Length > 55)
                        continue;
                }

                // Merge wrapped second line of a large/bold heading when contiguous and identical style.
                if (i + 1 < lines.Count)
                {
                    var next = lines[i + 1];
                    float dy = line.BaseY - next.BaseY;
                    int combinedLen = text.Length + 1 + next.Text.Length;
                    bool withinMergedBudget = hasNumberPrefix
                        ? combinedLen <= 105
                        : (combinedLen <= 78 && CountWords(text) + CountWords(next.Text) <= 11);

                    if (dy > 0 && dy < line.FontSize * 1.65f &&
                        Math.Abs(next.FontSize - line.FontSize) <= 0.8f &&
                        next.StartsBold == line.StartsBold &&
                        !LooksLikeNumberedHeadingStart(next.Text) &&
                        !IsGarbledOrMathSymbolNoise(next.Text) &&
                        !IsNearAny(next.BaseY, tableRowYs, 3.5f) &&
                        withinMergedBudget &&
                        !text.EndsWith('.') &&
                        !LooksLikeProseSentence(text))
                    {
                        // Only merge if next line itself looks like a continuation of a title (not prose body).
                        if (clearlyLarger || next.MostlyBold)
                        {
                            text = $"{text} {next.Text.Trim()}";
                            i++;
                        }
                    }
                }

                string clean = CleanHeadingTitle(text);
                if (clean.Length < 2)
                    continue;

                int? explicitLevel = InferExplicitHeadingLevel(clean);
                candidates.Add(new HeadingCandidate(clean, p, line.TopY, line.FontSize, line.StartsBold, hasNumberPrefix, explicitLevel));
            }
        }

        if (candidates.Count < 2)
            return null;

        // Build clean level mapping from distinct size buckets + explicit numbering levels.
        var sizeTiers = candidates
            .Select(c => (int)Math.Round(c.FontSize * 2f))
            .Distinct()
            .OrderByDescending(s => s)
            .ToList();

        var flat = new List<FlatOutlineItem>(candidates.Count);
        foreach (var c in candidates)
        {
            int level;
            if (c.ExplicitLevel is int exp)
            {
                level = exp;
            }
            else
            {
                int bucket = (int)Math.Round(c.FontSize * 2f);
                int tierIdx = sizeTiers.IndexOf(bucket);
                level = Math.Clamp(tierIdx, 0, 4);
            }

            flat.Add(new FlatOutlineItem(c.Text, level, c.PageIndex, c.TopY));
        }

        return flat;
    }

    private static List<float> DetectTableRowYs(List<PageLine> lines, float pageWidth)
    {
        var tableYs = new List<float>();
        for (int i = 0; i < lines.Count; i++)
        {
            var a = lines[i];
            float aWidth = a.Right - a.Left;
            if (aWidth <= 0) continue;

            for (int j = i + 1; j < lines.Count; j++)
            {
                var b = lines[j];
                if (Math.Abs(a.BaseY - b.BaseY) > 3.5f)
                    continue;

                // Two distinct separated segments on the same Y baseline where neither spans most of page width.
                float gap = Math.Max(b.Left - a.Right, a.Left - b.Right);
                float bWidth = b.Right - b.Left;
                if (gap >= 14f && aWidth < pageWidth * 0.55f && bWidth < pageWidth * 0.55f)
                {
                    tableYs.Add(a.BaseY);
                    break;
                }
            }
        }
        return tableYs;
    }

    private static bool IsNearAny(float value, List<float> targets, float tol)
    {
        for (int i = 0; i < targets.Count; i++)
        {
            if (Math.Abs(value - targets[i]) <= tol)
                return true;
        }
        return false;
    }

    private static bool IsNumericHeavyLine(string text)
    {
        int digits = 0;
        int lettersOrCjk = 0;
        foreach (char c in text)
        {
            if (char.IsDigit(c)) digits++;
            else if (char.IsLetter(c)) lettersOrCjk++;
        }

        if (lettersOrCjk == 0) return true;
        return digits > lettersOrCjk && digits >= 4;
    }

    private static bool IsMidSentenceOrSentenceFragment(string text, bool hasNumberPrefix)
    {
        if (text.Contains('。'))
            return true;

        char last = text[^1];
        if (last is ',' or ';' or '=' or '+' or '/' or '(' or '[' or '。' or '，' or '；' or '、')
            return true;

        int commas = 0;
        foreach (char c in text)
        {
            if (c is ',' or '，') commas++;
        }
        if (commas >= 2)
            return true;

        // Filename / identifier tokens (e.g. "Pres_slides_group_Surname") are not document headings.
        if (text.Contains('_') && !text.Contains(' '))
            return true;

        if (EndOfPaperRegex().IsMatch(text))
            return true;

        if (!hasNumberPrefix)
        {
            if (InternalSentenceBreakRegex().IsMatch(text))
                return true;
            if (text.Length > 78 || CountWords(text) >= 12)
                return true;
        }

        // Ends with sentence period and looks like a prose clause (>= 35 chars or >= 5 words).
        if (last == '.' && !hasNumberPrefix && (text.Length >= 35 || CountWords(text) >= 5))
            return true;

        // Starts with lowercase ASCII letter (not numbered, e.g. wrapped sentence line).
        if (!hasNumberPrefix && char.IsAsciiLetterLower(text[0]))
            return true;

        // Trailing lowercase conjunction/preposition/article strongly suggests mid-sentence wrap.
        if (!hasNumberPrefix && TrailingLowerConnectorRegex().IsMatch(text))
            return true;

        return false;
    }

    private static bool LooksLikeProseSentence(string text)
    {
        if (text.Length >= 80 && CountWords(text) >= 12)
            return true;
        return text.EndsWith('.') && CountWords(text) >= 6;
    }

    private static int CountWords(string text)
    {
        int count = 0;
        bool inWord = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }
        return count;
    }

    private static bool LooksLikeNumberedHeadingStart(string text)
    {
        return NumberedPrefixRegex().IsMatch(text) ||
               ChapterPrefixRegex().IsMatch(text) ||
               PartPrefixRegex().IsMatch(text) ||
               ChineseSectionPrefixRegex().IsMatch(text);
    }

    private static int? InferExplicitHeadingLevel(string text)
    {
        if (PartPrefixRegex().IsMatch(text))
            return 0;
        if (ChapterPrefixRegex().IsMatch(text))
            return 0;
        if (ChineseSectionPrefixRegex().IsMatch(text))
            return 1;

        var m = NumberedPrefixRegex().Match(text);
        if (m.Success)
        {
            int dots = m.Groups["num"].Value.Count(c => c == '.');
            return Math.Clamp(1 + dots, 1, 5);
        }

        return null;
    }

    #endregion

    #region Hierarchy & Shared Line Extraction

    private sealed record FlatOutlineItem(string Title, int Level, int PageIndex, float? Top);

    private static List<PdfOutlineNode> BuildHierarchy(List<FlatOutlineItem> items)
    {
        var roots = new List<PdfOutlineNode>();
        var stack = new Stack<(int Level, PdfOutlineNode Node)>();

        foreach (var item in items)
        {
            var node = new PdfOutlineNode
            {
                Title = item.Title,
                PageIndex = item.PageIndex,
                Top = item.Top
            };

            while (stack.Count > 0 && stack.Peek().Level >= item.Level)
                stack.Pop();

            if (stack.Count == 0)
                roots.Add(node);
            else
                stack.Peek().Node.Children.Add(node);

            stack.Push((item.Level, node));
        }

        return roots;
    }

    private static int CountNodes(IReadOnlyList<PdfOutlineNode> nodes)
    {
        int total = 0;
        var stack = new Stack<PdfOutlineNode>(nodes.Count);
        for (int i = nodes.Count - 1; i >= 0; i--)
            stack.Push(nodes[i]);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            total++;
            for (int i = current.Children.Count - 1; i >= 0; i--)
                stack.Push(current.Children[i]);
        }
        return total;
    }

    private sealed class PageLine
    {
        public string Text { get; init; } = string.Empty;
        public float Left { get; init; }
        public float Right { get; init; }
        public float BaseY { get; init; }
        public float TopY { get; init; }
        public float FontSize { get; init; }
        public bool StartsBold { get; init; }
        public bool MostlyBold { get; init; }
        public bool IsAllMono { get; init; }
        public int VisibleCharCount { get; init; }
        public float MaxHorizontalGap { get; init; }
        public float SecondMaxHorizontalGap { get; init; }
        public float TrailingTokenGap { get; init; }
    }

    private readonly struct GlyphInfo
    {
        public int OriginalIndex { get; init; }
        public char Char { get; init; }
        public float Left { get; init; }
        public float Right { get; init; }
        public float Bottom { get; init; }
        public float Top { get; init; }
        public float CenterY { get; init; }
        public float FontSize { get; init; }
        public bool IsBold { get; init; }
        public bool IsMono { get; init; }
        public bool PrecededBySpace { get; init; }
    }

    private static int CountPageCharsFast(IntPtr document, int pageIndex)
    {
        IntPtr page = FPDF_LoadPage(document, pageIndex);
        if (page == IntPtr.Zero) return 0;

        IntPtr textPage = IntPtr.Zero;
        try
        {
            textPage = FPDFText_LoadPage(page);
            if (textPage == IntPtr.Zero) return 0;
            return Math.Max(0, FPDFText_CountChars(textPage));
        }
        finally
        {
            if (textPage != IntPtr.Zero) FPDFText_ClosePage(textPage);
            FPDF_ClosePage(page);
        }
    }

    private static List<PageLine> ExtractPageLines(
        IntPtr document,
        int pageIndex,
        float pageWidth,
        float pageHeight)
    {
        IntPtr page = FPDF_LoadPage(document, pageIndex);
        if (page == IntPtr.Zero)
            return new List<PageLine>();

        IntPtr textPage = IntPtr.Zero;
        IntPtr fontBuf = IntPtr.Zero;
        try
        {
            float cropLeft = 0f, cropBottom = 0f, cropRight = pageWidth, cropTop = pageHeight;
            if (FPDF_GetPageBoundingBox(page, out var bbox) != 0)
            {
                cropLeft = Math.Min(bbox.left, bbox.right);
                cropRight = Math.Max(bbox.left, bbox.right);
                cropBottom = Math.Min(bbox.bottom, bbox.top);
                cropTop = Math.Max(bbox.bottom, bbox.top);
            }

            textPage = FPDFText_LoadPage(page);
            if (textPage == IntPtr.Zero)
                return new List<PageLine>();

            int count = FPDFText_CountChars(textPage);
            if (count <= 0)
                return new List<PageLine>();

            const int fontBufSize = 256;
            fontBuf = Marshal.AllocHGlobal(fontBufSize);

            var glyphs = new List<GlyphInfo>(Math.Min(count, 4096));
            bool pendingSpace = false;

            for (int i = 0; i < count; i++)
            {
                uint unicode = FPDFText_GetUnicode(textPage, i);
                if (unicode == 0 || unicode > 0xFFFF)
                    continue;

                if (unicode == '\r' || unicode == '\n')
                {
                    pendingSpace = true;
                    continue;
                }

                char ch = (char)unicode;
                if (char.IsControl(ch) && ch != '\t')
                    continue;

                if (char.IsWhiteSpace(ch))
                {
                    pendingSpace = true;
                    continue;
                }

                if (FPDFText_GetLooseCharBox(textPage, i, out var rect) == 0)
                    continue;

                float gLeft = Math.Min(rect.left, rect.right);
                float gRight = Math.Max(rect.left, rect.right);
                float gBottom = Math.Min(rect.bottom, rect.top);
                float gTop = Math.Max(rect.bottom, rect.top);

                float cx = (gLeft + gRight) * 0.5f;
                float cy = (gBottom + gTop) * 0.5f;

                // Filter out glyphs outside CropBox (e.g. Apple Quartz PDFContext re-saves).
                if (cx < cropLeft - 1f || cx > cropRight + 1f ||
                    cy < cropBottom - 1f || cy > cropTop + 1f)
                {
                    pendingSpace = false;
                    continue;
                }

                float effSize = (float)FPDFText_GetFontSize(textPage, i);
                if (FPDFText_GetMatrix(textPage, i, out var m) != 0)
                {
                    double sx = Math.Sqrt(m.a * m.a + m.b * m.b);
                    double sy = Math.Sqrt(m.c * m.c + m.d * m.d);
                    double scale = Math.Max(sx, sy);
                    if (scale is > 0.05 and < 200.0 && effSize > 0)
                    {
                        float scaled = (float)(effSize * scale);
                        if (scaled is >= 3f and <= 180f)
                            effSize = scaled;
                    }
                }

                if (effSize <= 0.5f)
                {
                    float h = gTop - gBottom;
                    effSize = h > 1f ? h : 10f;
                }

                int weight = FPDFText_GetFontWeight(textPage, i);
                uint nameLen = FPDFText_GetFontInfo(textPage, i, fontBuf, fontBufSize, out int flags);
                string fontName = nameLen > 1
                    ? Marshal.PtrToStringUTF8(fontBuf) ?? string.Empty
                    : string.Empty;

                bool isBold = IsBoldFont(weight, flags, fontName);
                bool isMono = IsMonoFont(flags, fontName);

                glyphs.Add(new GlyphInfo
                {
                    OriginalIndex = i,
                    Char = ch,
                    Left = gLeft,
                    Right = gRight,
                    Bottom = gBottom,
                    Top = gTop,
                    CenterY = cy,
                    FontSize = effSize,
                    IsBold = isBold,
                    IsMono = isMono,
                    PrecededBySpace = pendingSpace
                });
                pendingSpace = false;
            }

            return GroupGlyphsIntoLines(glyphs);
        }
        finally
        {
            if (fontBuf != IntPtr.Zero) Marshal.FreeHGlobal(fontBuf);
            if (textPage != IntPtr.Zero) FPDFText_ClosePage(textPage);
            FPDF_ClosePage(page);
        }
    }

    private static List<PageLine> GroupGlyphsIntoLines(List<GlyphInfo> glyphs)
    {
        if (glyphs.Count == 0)
            return new List<PageLine>();

        // Sort top-to-bottom (CenterY descending), then left-to-right.
        glyphs.Sort((a, b) =>
        {
            int cy = b.CenterY.CompareTo(a.CenterY);
            return cy != 0 ? cy : a.Left.CompareTo(b.Left);
        });

        var bands = new List<List<GlyphInfo>>();
        var currentBand = new List<GlyphInfo> { glyphs[0] };
        float bandY = glyphs[0].CenterY;
        float bandSize = glyphs[0].FontSize;

        for (int i = 1; i < glyphs.Count; i++)
        {
            var g = glyphs[i];
            float tol = Math.Max(2.5f, Math.Min(bandSize, g.FontSize) * 0.45f);
            if (Math.Abs(g.CenterY - bandY) <= tol)
            {
                currentBand.Add(g);
                int n = currentBand.Count;
                bandY = ((bandY * (n - 1)) + g.CenterY) / n;
            }
            else
            {
                bands.Add(currentBand);
                currentBand = new List<GlyphInfo> { g };
                bandY = g.CenterY;
                bandSize = g.FontSize;
            }
        }
        bands.Add(currentBand);

        var lines = new List<PageLine>(bands.Count);
        var sb = new StringBuilder(128);

        foreach (var band in bands)
        {
            band.Sort((a, b) =>
            {
                int cmp = a.Left.CompareTo(b.Left);
                return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
            });

            sb.Clear();
            float left = float.PositiveInfinity;
            float right = float.NegativeInfinity;
            float topY = float.NegativeInfinity;
            float baseYSum = 0f;
            float sizeSum = 0f;
            int visCount = 0;
            int boldCount = 0;
            int monoCount = 0;
            int startBoldCheck = 0;
            int startBoldHits = 0;
            float maxGap = 0f;
            float secondMaxGap = 0f;
            float currentTokenGap = 0f;
            float prevVisRight = float.NaN;
            int prevOrigIndex = -1;

            for (int i = 0; i < band.Count; i++)
            {
                var g = band[i];

                if (!float.IsNaN(prevVisRight))
                {
                    float gap = g.Left - prevVisRight;
                    if (gap > maxGap)
                    {
                        secondMaxGap = maxGap;
                        maxGap = gap;
                    }
                    else if (gap > secondMaxGap)
                    {
                        secondMaxGap = gap;
                    }

                    bool explicitSpace = g.PrecededBySpace && g.OriginalIndex > prevOrigIndex;
                    bool gapSpace = gap > Math.Max(2.8f, g.FontSize * 0.34f);

                    if ((explicitSpace || gapSpace) && sb.Length > 0)
                    {
                        sb.Append(' ');
                        currentTokenGap = gap;
                    }
                }

                sb.Append(g.Char);
                prevVisRight = float.IsNaN(prevVisRight) ? g.Right : Math.Max(prevVisRight, g.Right);
                prevOrigIndex = g.OriginalIndex;

                if (g.Left < left) left = g.Left;
                if (g.Right > right) right = g.Right;
                if (g.Top > topY) topY = g.Top;
                baseYSum += g.CenterY;
                sizeSum += g.FontSize;
                visCount++;

                if (g.IsBold) boldCount++;
                if (g.IsMono) monoCount++;

                if (startBoldCheck < 3)
                {
                    startBoldCheck++;
                    if (g.IsBold) startBoldHits++;
                }
            }

            if (visCount == 0)
                continue;

            string text = sb.ToString().Trim();
            if (text.Length == 0)
                continue;

            bool startsBold = startBoldCheck > 0 && startBoldHits >= Math.Min(2, startBoldCheck);
            bool mostlyBold = boldCount * 10 >= visCount * 7;
            bool isAllMono = monoCount * 10 >= visCount * 85 / 10;

            lines.Add(new PageLine
            {
                Text = text,
                Left = left,
                Right = right,
                BaseY = baseYSum / visCount,
                TopY = topY,
                FontSize = sizeSum / visCount,
                StartsBold = startsBold,
                MostlyBold = mostlyBold,
                IsAllMono = isAllMono,
                VisibleCharCount = visCount,
                MaxHorizontalGap = maxGap,
                SecondMaxHorizontalGap = secondMaxGap,
                TrailingTokenGap = currentTokenGap
            });
        }

        // Preserve visual top-to-bottom order.
        lines.Sort((a, b) => b.BaseY.CompareTo(a.BaseY));
        return lines;
    }

    private static bool IsBoldFont(int weight, int flags, string fontName)
    {
        if (weight >= 600 || (flags & FlagForceBold) != 0)
            return true;

        if (string.IsNullOrEmpty(fontName))
            return false;

        return fontName.Contains("Bold", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("CMBX", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("CMSSBX", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("SFBX", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("ECBX", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("LMBX", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Semibold", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Demi", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Black", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Heavy", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("SimHei", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMonoFont(int flags, string fontName)
    {
        if ((flags & FlagFixedPitch) != 0)
            return true;

        if (string.IsNullOrEmpty(fontName))
            return false;

        return fontName.Contains("CMTT", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("SFTT", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("ECTT", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("LMTT", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Mono", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Courier", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Consolas", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Inconsolata", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Typewriter", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadPageLabel(IntPtr document, int pageIndex)
    {
        uint needed = FPDF_GetPageLabel(document, pageIndex, IntPtr.Zero, 0);
        if (needed <= 2 || needed > 256)
            return null;

        IntPtr buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            uint written = FPDF_GetPageLabel(document, pageIndex, buf, needed);
            return written > 2 ? Marshal.PtrToStringUni(buf)?.Trim() : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    #endregion

    #region Helpers & Regex

    private static bool IsGarbledOrMathSymbolNoise(string text)
    {
        int vis = 0;
        int pua = 0;
        int rareMojibake = 0;

        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
                continue;
            vis++;

            if (c is >= '\uE000' and <= '\uF8FF' or '\uFFFD')
                pua++;
            else if (c is >= '\u6F00' and <= '\u703F' &&
                     c is not ('汉' or '江' or '河' or '法' or '波' or '注' or '测' or '流' or '源' or '深' or '演' or '漏' or '点' or '灯' or '漫' or '潘' or '潜' or '潮' or '澄' or '澈' or '澎' or '澳' or '激' or '濒' or '瀑' or '灌' or '火' or '灰' or '灵' or '灾' or '炉' or '炎'))
                rareMojibake++;
        }

        if (vis == 0)
            return true;
        if (pua >= 2 && (vis - pua <= 6 || pua * 4 >= vis))
            return true;
        if (pua * 3 >= vis)
            return true;
        if (rareMojibake >= 3 && rareMojibake * 3 >= vis)
            return true;

        return false;
    }

    private static string CleanHeadingTitle(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c is >= '\uE000' and <= '\uF8FF' or '\uFFFD')
                sb.Append(' ');
            else
                sb.Append(c);
        }

        string cleaned = MultiSpaceRegex().Replace(sb.ToString().Trim(), " ")
            .TrimStart('•', '▪', '▸', '►', '➢', '', '', ' ')
            .Trim();
        return cleaned.Length > 140 ? cleaned[..140].TrimEnd() : cleaned;
    }

    private static string CleanTocDotsAndPadding(string raw)
    {
        string s = TrailingDotLeaderRegex().Replace(raw, string.Empty);
        return MultiSpaceRegex().Replace(s.Trim(), " ");
    }

    private static bool LooksLikeYearOrDecimal(string titlePart, string pageToken)
    {
        if (titlePart.EndsWith('.') && int.TryParse(pageToken, out _))
            return true;
        if ((titlePart.EndsWith('(') || titlePart.EndsWith('[')) && pageToken.Length == 4)
            return true;
        return false;
    }

    private static bool IsPurePageToken(string text)
    {
        string s = text.Trim();
        if (int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return true;
        if (SlidePageFractionRegex().IsMatch(s))
            return true;
        return ParseRomanNumeral(s) is not null;
    }

    private static int? ParseRomanNumeral(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 10)
            return null;

        string lower = token.ToLowerInvariant();
        int total = 0;
        int prev = 0;
        for (int i = lower.Length - 1; i >= 0; i--)
        {
            int val = lower[i] switch
            {
                'i' => 1,
                'v' => 5,
                'x' => 10,
                'l' => 50,
                'c' => 100,
                _ => 0
            };
            if (val == 0) return null;
            total += val < prev ? -val : val;
            prev = val;
        }
        return total is >= 1 and <= 200 ? total : null;
    }

    private static bool ContainsLettersOrCjk(string text)
    {
        foreach (char c in text)
        {
            if (char.IsLetter(c))
                return true;
        }
        return false;
    }

    private static string StripLeadingNumbering(string title)
    {
        string s = title.Trim();
        s = LeadingTocPrefixStripRegex().Replace(s, string.Empty);
        return s.Trim();
    }

    private static string NormalizeForMatch(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^(?<title>.+?)(?:\s*(?:\.{2,}|(?:\.\s*){3,}|·{2,}|(?:·\s*){3,}|…+)\s*|\s{2,})(?<page>[0-9]{1,4}|[ivxlcIVXLC]{1,8})$")]
    private static partial Regex TocEntryRegex();

    [GeneratedRegex(@"^(?<title>.+?)\s+(?<page>[0-9]{1,4}|[ivxlcIVXLC]{1,8})$")]
    private static partial Regex SingleSpaceTocEntryRegex();

    [GeneratedRegex(@"(?:\s*(?:\.{2,}|(?:\.\s*){3,}|·{2,}|(?:·\s*){3,}|…+))+\s*$")]
    private static partial Regex TrailingDotLeaderRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"\d")]
    private static partial Regex DigitMaskRegex();

    [GeneratedRegex(@"^(?:Part|PART)\s+[IVXLCDM0-9]+\b")]
    private static partial Regex PartPrefixRegex();

    [GeneratedRegex(@"^[IVX]{1,4}\s+[A-Z]")]
    private static partial Regex RomanPartPrefixRegex();

    [GeneratedRegex(@"^(?:(?:Chapter|CHAPTER)\s+[0-9]+|第\s*[0-9一二三四五六七八九十百]+\s*[章篇])\b?")]
    private static partial Regex ChapterPrefixRegex();

    [GeneratedRegex(@"^(?:Appendix\s+[A-Z]|[A-Z])\s+\S")]
    private static partial Regex AppendixSinglePrefixRegex();

    [GeneratedRegex(@"^第\s*[0-9一二三四五六七八九十百]+\s*节|^[一二三四五六七八九十]+、")]
    private static partial Regex ChineseSectionPrefixRegex();

    [GeneratedRegex(@"^(?<num>(?:[A-Z]|\d{1,3})(?:\.\d{1,3})*)\.?\s+\S")]
    private static partial Regex NumberedPrefixRegex();

    [GeneratedRegex(@"^(?:Figure|Fig\.|Table|Algorithm|Listing|图|表)\s*\d+(?:\.\d+)*\s*[:.]", RegexOptions.IgnoreCase)]
    private static partial Regex CaptionRegex();

    [GeneratedRegex(@"^\d+\s*/\s*\d+$")]
    private static partial Regex SlidePageFractionRegex();

    [GeneratedRegex(@"\s+(?:and|or|of|the|in|on|at|to|for|with|by|from|is|are|was|were|that|which|as)$")]
    private static partial Regex TrailingLowerConnectorRegex();

    [GeneratedRegex(@"^(?:(?:Part|Chapter|Appendix)\s+[A-Z0-9IVXLCDM]+[:.\s]*|(?:[A-Z]|\d{1,3})(?:\.\d{1,3})*\.?\s+|第\s*[0-9一二三四五六七八九十百]+\s*[章节]\s*)", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingTocPrefixStripRegex();

    [GeneratedRegex(@"^(?:End\s+of\s+(?:question\s+)?paper\b|Page\s+\d+\s+of\s+\d+\b)", RegexOptions.IgnoreCase)]
    private static partial Regex EndOfPaperRegex();

    [GeneratedRegex(@"[a-z]{2,}\.\s+[A-Z][a-z]{2,}")]
    private static partial Regex InternalSentenceBreakRegex();

    #endregion

    #region PDFium Native Interop

    [StructLayout(LayoutKind.Sequential)]
    private struct FsRectF
    {
        public float left;
        public float top;
        public float right;
        public float bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FsMatrix
    {
        public float a;
        public float b;
        public float c;
        public float d;
        public float e;
        public float f;
    }

    private const string PdfiumDll = "pdfium.dll";

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_LoadPage(IntPtr document, int page_index);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_ClosePage(IntPtr page);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_GetPageBoundingBox(IntPtr page, out FsRectF rect);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDF_CountNamedDests(IntPtr document);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_GetNamedDest(IntPtr document, int index, IntPtr buffer, ref int buflen);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFDest_GetDestPageIndex(IntPtr document, IntPtr dest);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFDest_GetLocationInPage(
        IntPtr dest,
        out int hasXCoord,
        out int hasYCoord,
        out int hasZoom,
        out float x,
        out float y,
        out float zoom);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDF_GetPageLabel(IntPtr document, int page_index, IntPtr buffer, uint buflen);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFText_LoadPage(IntPtr page);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFText_ClosePage(IntPtr text_page);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_CountChars(IntPtr text_page);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDFText_GetUnicode(IntPtr text_page, int index);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern double FPDFText_GetFontSize(IntPtr text_page, int index);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_GetFontWeight(IntPtr text_page, int index);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDFText_GetFontInfo(
        IntPtr text_page,
        int index,
        IntPtr buffer,
        uint buflen,
        out int flags);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_GetLooseCharBox(IntPtr text_page, int index, out FsRectF rect);

    [DllImport(PdfiumDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_GetMatrix(IntPtr text_page, int index, out FsMatrix matrix);

    #endregion
}
