using System.Diagnostics;
using System.Text.Json;
using FeasibilityPoc.Core;

if (args.Length == 0)
{
    Console.Error.WriteLine("usage: PdfiumBench <file.pdf> [--width 1600] [--pages 12] [--tile 512] [--dark] [--verify-pooled] [--out result.json]");
    Console.Error.WriteLine("       PdfiumBench --verify-phase2");
    Console.Error.WriteLine("       PdfiumBench --verify-annotations");
    Console.Error.WriteLine("       PdfiumBench --verify-search");
    return 2;
}

if (args[0] == "--verify-phase2")
    return RunPhase2Verification();
if (args[0] == "--verify-annotations")
    return RunAnnotationsVerification();
if (args[0] == "--verify-search")
    return RunSearchVerification();

string path = args[0];
int width = GetInt("--width", 1600);
int maxPages = GetInt("--pages", 12);
int tile = GetInt("--tile", 512);
bool dark = args.Contains("--dark");
bool verifyPooled = args.Contains("--verify-pooled");
int outlineLimit = GetInt("--outline-limit", 12);
string? outPath = GetString("--out");

var open = Stopwatch.StartNew();
using var doc = new PdfiumDocument(path);
open.Stop();

Console.WriteLine($"file: {path}");
Console.WriteLine($"pages: {doc.PageCount}; outline roots: {doc.Outline.Count}; outlineNodeCount: {doc.OutlineNodeCount}; outlineSource: {doc.OutlineSource}; open+metadata: {open.Elapsed.TotalMilliseconds:F1} ms");
Console.WriteLine($"first page: {doc.Pages[0].WidthPoints:F1} x {doc.Pages[0].HeightPoints:F1} pt, rotate={doc.Pages[0].Rotation}");

void PrintOutline(IEnumerable<PdfOutlineNode> nodes, int depth, ref int shown)
{
    foreach (var node in nodes)
    {
        if (shown < outlineLimit)
        {
            Console.WriteLine($"  {new string(' ', depth * 2)}- {node.Title} -> p.{node.PageIndex + 1}");
            shown++;
        }
        PrintOutline(node.Children, depth + 1, ref shown);
    }
}

int shownNodes = 0;
PrintOutline(doc.Outline, 0, ref shownNodes);

int pagesToRender = Math.Min(maxPages, doc.PageCount);
var fullTimes = new List<double>();
var tileTotals = new List<double>();
var tileCounts = new List<int>();
var perPage = new List<object>();
long totalPixels = 0;

for (int i = 0; i < pagesToRender; i++)
{
    var pg = doc.Pages[i];
    int h = Math.Max(1, (int)Math.Round(width * pg.HeightPoints / pg.WidthPoints));
    // warm-up once for the first page so JIT / font-cache cost does not pollute the series
    if (i == 0)
        _ = doc.RenderPage(i, width, h, dark);

    var sw = Stopwatch.StartNew();
    byte[] pixels = doc.RenderPage(i, width, h, dark);
    sw.Stop();
    if (pixels.Length != width * h * 4) throw new Exception("unexpected buffer length");

    if (verifyPooled)
    {
        using PooledPageBitmap? pooled = doc.TryRenderPagePooled(i, width, h, dark, () => false);
        if (pooled is null || pooled.ByteLength != pixels.Length)
            throw new Exception($"pooled buffer mismatch on page {i + 1}");
        if (i == 0 && !pooled.Buffer.AsSpan(0, pooled.ByteLength).SequenceEqual(pixels))
            throw new Exception("pooled pixel parity failed on page 1");
    }

    var tileSw = Stopwatch.StartNew();
    int count = 0;
    for (int ty = 0; ty < h; ty += tile)
    {
        for (int tx = 0; tx < width; tx += tile)
        {
            int tw = Math.Min(tile, width - tx);
            int th = Math.Min(tile, h - ty);
            _ = doc.RenderTile(i, width, h, tx, ty, tw, th, dark);
            count++;
        }
    }
    tileSw.Stop();

    fullTimes.Add(sw.Elapsed.TotalMilliseconds);
    tileTotals.Add(tileSw.Elapsed.TotalMilliseconds);
    tileCounts.Add(count);
    totalPixels += (long)width * h;
    perPage.Add(new
    {
        page = i + 1,
        milliseconds = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
        tileMilliseconds = Math.Round(tileSw.Elapsed.TotalMilliseconds, 2),
        tileCount = count,
        pixels = (long)width * h
    });
    Console.WriteLine($"p{i + 1,3}: {width}x{h}  full {sw.Elapsed.TotalMilliseconds,7:F1} ms | {count,2} tiles {tileSw.Elapsed.TotalMilliseconds,7:F1} ms");
}

var sorted = fullTimes.OrderBy(x => x).ToList();
if (verifyPooled)
{
    var pg0 = doc.Pages[0];
    int h0 = Math.Max(1, (int)Math.Round(width * pg0.HeightPoints / pg0.WidthPoints));
    PooledPageBitmap? cancelled = doc.TryRenderPagePooled(0, width, h0, dark, () => true);
    if (cancelled is not null)
    {
        cancelled.Dispose();
        throw new Exception("cancellation check failed: expected null");
    }
    Console.WriteLine("pooled verification: PASS (parity + cancellation)");
}
var result = new
{
    file = Path.GetFullPath(path),
    fileSizeBytes = new FileInfo(path).Length,
    pageCount = doc.PageCount,
    outlineRootCount = doc.Outline.Count,
    outlineNodeCount = doc.OutlineNodeCount,
    outlineSource = doc.OutlineSource.ToString(),
    width,
    dark,
    measuredAt = DateTimeOffset.Now,
    environment = new
    {
        machine = Environment.MachineName,
        processors = Environment.ProcessorCount,
        os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        processArchitecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString()
    },
    openAndMetadataMs = Math.Round(open.Elapsed.TotalMilliseconds, 2),
    pagesRendered = pagesToRender,
    totalPixels,
    fullPageMs = fullTimes.Count > 0 ? new
    {
        median = Math.Round(Median(fullTimes), 2),
        mean = Math.Round(fullTimes.Average(), 2),
        p95 = Math.Round(sorted[(int)Math.Floor((sorted.Count - 1) * 0.95)], 2),
        max = Math.Round(sorted[^1], 2)
    } : new { median = 0.0, mean = 0.0, p95 = 0.0, max = 0.0 },
    tileMs = tileTotals.Count > 0 ? new
    {
        medianTotal = Math.Round(Median(tileTotals), 2),
        meanTotal = Math.Round(tileTotals.Average(), 2),
        meanTileCount = tileCounts.Average()
    } : new { medianTotal = 0.0, meanTotal = 0.0, meanTileCount = 0.0 },
    perPage
};

string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
Console.WriteLine();
Console.WriteLine(json);
if (!string.IsNullOrWhiteSpace(outPath))
    File.WriteAllText(outPath, json);
return 0;

static double Median(List<double> values)
{
    if (values.Count == 0) return 0;
    var sorted = values.OrderBy(v => v).ToList();
    int mid = sorted.Count / 2;
    return sorted.Count % 2 == 0 ? (sorted[mid - 1] + sorted[mid]) / 2 : sorted[mid];
}

int GetInt(string name, int fallback)
{
    int idx = Array.IndexOf(args, name);
    return idx >= 0 && idx + 1 < args.Length && int.TryParse(args[idx + 1], out int value) ? value : fallback;
}

string? GetString(string name)
{
    int idx = Array.IndexOf(args, name);
    return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
}

static int RunPhase2Verification()
{
    string samplePdf = Path.GetFullPath("samples/feasibility-sample.pdf");
    if (!File.Exists(samplePdf))
        throw new FileNotFoundException("Sample PDF not found.", samplePdf);

    // 1. TryRenderTilePooled parity, high-zoom >4096 virtual canvas, and cancellation
    using (var doc = new PdfiumDocument(samplePdf))
    {
        PdfPageInfo pg0 = doc.Pages[0];
        const int fullW = 1600;
        int fullH = Math.Max(1, (int)Math.Round(fullW * pg0.HeightPoints / pg0.WidthPoints));
        byte[] full = doc.RenderPage(0, fullW, fullH, darkMode: false);

        const int tileX = 320;
        const int tileY = 240;
        const int tileW = 512;
        const int tileH = 512;
        using PooledPageBitmap? tile = doc.TryRenderTilePooled(0, fullW, fullH, tileX, tileY, tileW, tileH, darkMode: false);
        if (tile is null)
            throw new Exception("TryRenderTilePooled unexpectedly returned null.");

        int maxDiff = 0;
        int diffPixels = 0;
        for (int row = 0; row < tileH; row++)
        {
            int fullRowOffset = ((tileY + row) * fullW + tileX) * 4;
            int tileRowOffset = row * tileW * 4;
            for (int colBytes = 0; colBytes < tileW * 4; colBytes++)
            {
                int diff = Math.Abs(full[fullRowOffset + colBytes] - tile.Buffer[tileRowOffset + colBytes]);
                if (diff > 0) diffPixels++;
                if (diff > maxDiff) maxDiff = diff;
            }
        }
        if (maxDiff > 2)
            throw new Exception($"Tile pixel parity mismatch: maxDiff={maxDiff}, diffBytes={diffPixels}");

        int hiW = 8000;
        int hiH = Math.Max(1, (int)Math.Round(hiW * pg0.HeightPoints / pg0.WidthPoints));
        using PooledPageBitmap? hiTile = doc.TryRenderTilePooled(0, hiW, hiH, 1600, 1200, 1024, 1024, darkMode: false);
        if (hiTile is null || hiTile.ByteLength != 1024 * 1024 * 4)
            throw new Exception("High-zoom 8000px tile rendering failed.");

        bool hasNonWhite = false;
        for (int i = 0; i < hiTile.ByteLength; i += 4)
        {
            if (hiTile.Buffer[i] != 255 || hiTile.Buffer[i + 1] != 255 || hiTile.Buffer[i + 2] != 255)
            {
                hasNonWhite = true;
                break;
            }
        }
        if (!hasNonWhite)
            throw new Exception("High-zoom tile buffer is unexpectedly blank.");

        using PooledPageBitmap? cancelled = doc.TryRenderTilePooled(0, hiW, hiH, 0, 0, 512, 512, false, () => true);
        if (cancelled is not null)
            throw new Exception("Cancelled TryRenderTilePooled expected null.");

        Console.WriteLine($"PASS [1/4] TryRenderTilePooled parity (maxDiff={maxDiff}), 8000px virtual tile ({hiW}x{hiH}), and cancellation");

        // 2. Interactive text layer: hit-test, word range, selection rects, text extraction & search
        PdfPageInteractiveData interactive = doc.GetPageInteractiveData(0);
        if (interactive.CharCount == 0)
            throw new Exception("Expected readable characters on sample page 1.");

        int probeIdx = -1;
        for (int i = 0; i < interactive.CharCount; i++)
        {
            if (!interactive.CharBoxes[i].IsEmpty && char.IsLetterOrDigit((char)interactive.Codepoints[i]))
            {
                probeIdx = i;
                break;
            }
        }
        if (probeIdx < 0)
            throw new Exception("No visible alphanumeric glyph found on sample page 1.");

        PdfNormalizedRect probeBox = interactive.CharBoxes[probeIdx];
        int hit = interactive.HitTestCharIndex(probeBox.CenterX, probeBox.CenterY, snapForDrag: false);
        if (hit < 0)
            throw new Exception("HitTestCharIndex failed on valid glyph center.");

        (int wStart, int wEnd) = interactive.GetWordRangeAt(hit);
        string word = interactive.ExtractText(wStart, wEnd);
        List<PdfNormalizedRect> selRects = interactive.GetSelectionRects(wStart, wEnd);
        if (string.IsNullOrWhiteSpace(word) || selRects.Count == 0)
            throw new Exception($"Word selection failed (word='{word}', rects={selRects.Count}).");

        string fullText = interactive.ExtractAllText();
        string query = word.Length >= 3 ? word : "PDF";
        List<PdfSearchMatch> matches = doc.SearchDocument(query, matchCase: false);
        if (matches.Count == 0 || matches[0].Rects.Count == 0 || string.IsNullOrWhiteSpace(matches[0].Snippet))
            throw new Exception($"SearchDocument failed for '{query}'.");

        List<PdfSearchMatch> cancelledSearch = doc.SearchDocument(query, matchCase: false, shouldCancel: () => true);
        if (cancelledSearch.Count != 0)
            throw new Exception("Cancelled SearchDocument expected 0 results.");

        Console.WriteLine($"PASS [2/4] Text layer (chars={interactive.CharCount}, word='{word}', textLen={fullText.Length}) & SearchDocument ('{query}' -> {matches.Count} hits)");
    }

    // 3. Internal /Link extraction & hit-test on sample PDF table-of-contents page (or optional LUMAPDF_TEST_LINK_PDF)
    string? customLinkPdf = Environment.GetEnvironmentVariable("LUMAPDF_TEST_LINK_PDF");
    string linkPdf = !string.IsNullOrWhiteSpace(customLinkPdf) && File.Exists(customLinkPdf)
        ? customLinkPdf
        : samplePdf;

    using (var linkDoc = new PdfiumDocument(linkPdf))
    {
        var internalLinks = new List<(int Page, PdfPageLink Link, PdfPageInteractiveData Data)>();
        var externalLinks = new List<PdfPageLink>();
        int scanPages = Math.Min(linkDoc.PageCount, 5);
        for (int p = 0; p < scanPages; p++)
        {
            PdfPageInteractiveData pd = linkDoc.GetPageInteractiveData(p);
            foreach (PdfPageLink l in pd.Links)
            {
                if (l.Kind == PdfLinkKind.Internal)
                    internalLinks.Add((p, l, pd));
                else if (l.Kind == PdfLinkKind.ExternalUri)
                    externalLinks.Add(l);
            }
        }

        if (internalLinks.Count == 0)
            throw new Exception($"Expected internal TOC /Link annotations in {Path.GetFileName(linkPdf)}; found 0.");
        if (internalLinks.All(x => x.Link.TargetPageIndex <= 0))
            throw new Exception("Expected internal GoTo link targeting page > 1.");

        var probe = internalLinks[0];
        PdfPageLink? hitLink = probe.Data.HitTestLink(probe.Link.Bounds.CenterX, probe.Link.Bounds.CenterY);
        if (!ReferenceEquals(hitLink, probe.Link) && hitLink is null)
            throw new Exception("HitTestLink failed at link center.");

        Console.WriteLine($"PASS [3/4] /Link extraction & HitTestLink on {Path.GetFileName(linkPdf)} (internal={internalLinks.Count}, external={externalLinks.Count})");
    }

    // 4. Chinese /Contents annotation hit-testing & CJK search on sample PDF copy
    string tempZhPdf = Path.Combine(Path.GetTempPath(), $"luma-phase2-zh-{Guid.NewGuid():N}.pdf");
    File.Copy(samplePdf, tempZhPdf, overwrite: true);
    try
    {
        using (var writer = new PdfiumDocument(tempZhPdf))
        {
            writer.AddTextNoteAnnotation(0, 0.30, 0.30, 250, 204, 21, "测试中文批注：高刷新率光栅化与合成流水线");
            writer.SaveTo(tempZhPdf);
        }

        using (var annotDoc = new PdfiumDocument(tempZhPdf))
        {
            PdfPageInteractiveData pd0 = annotDoc.GetPageInteractiveData(0);
            if (pd0.Annotations.Count == 0)
                throw new Exception("Expected persisted Chinese /Contents annotation on page 1.");

            PdfPageAnnotation note = pd0.Annotations[0];
            if (!note.Contents.Contains("光栅化", StringComparison.Ordinal))
                throw new Exception("Expected Chinese /Contents annotation mentioning '光栅化'.");

            PdfPageAnnotation? hitAnnot = pd0.HitTestAnnotation(note.Bounds.CenterX, note.Bounds.CenterY);
            if (hitAnnot is null)
                throw new Exception("HitTestAnnotation failed at note center.");

            List<PdfSearchMatch> zhMatches = annotDoc.SearchDocument("光栅化");
            if (zhMatches.Count == 0)
                throw new Exception("Expected Chinese full-text search hits for '光栅化'.");

            Console.WriteLine($"PASS [4/4] /Contents Chinese annotation hit-test & CJK search ('光栅化' -> {zhMatches.Count} hits)");
        }
    }
    finally
    {
        try { if (File.Exists(tempZhPdf)) File.Delete(tempZhPdf); } catch { }
    }

    return 0;
}

static int RunAnnotationsVerification()
{
    string samplePdf = Path.GetFullPath("samples/feasibility-sample.pdf");
    if (!File.Exists(samplePdf))
        throw new FileNotFoundException("Sample PDF not found.", samplePdf);

    string tempPdf = Path.Combine(Path.GetTempPath(), $"luma-annot-verify-{Guid.NewGuid():N}.pdf");
    File.Copy(samplePdf, tempPdf, overwrite: true);
    try
    {
        byte[] baselineRender;
        int w = 1200;
        int h;
        int hlIndex;
        List<PdfNormalizedRect> wordRects;

        using (var doc = new PdfiumDocument(tempPdf))
        {
            PdfPageInfo pg0 = doc.Pages[0];
            h = Math.Max(1, (int)Math.Round(w * pg0.HeightPoints / pg0.WidthPoints));
            baselineRender = doc.RenderPage(0, w, h, darkMode: false, showAnnotations: false);

            PdfPageInteractiveData p0 = doc.GetPageInteractiveData(0);
            int probe = -1;
            for (int i = 0; i < p0.CharCount; i++)
            {
                if (!p0.CharBoxes[i].IsEmpty && char.IsLetterOrDigit((char)p0.Codepoints[i]))
                {
                    probe = i;
                    break;
                }
            }
            if (probe < 0)
                throw new Exception("No visible text character found on sample page 1.");

            (int ws, int we) = p0.GetWordRangeAt(probe);
            wordRects = p0.GetSelectionRects(ws, we);
            if (wordRects.Count == 0)
                throw new Exception("No selection rects found for sample word.");

            hlIndex = doc.AddMarkupAnnotation(0, PdfAnnotationSubtypes.Highlight, wordRects, 250, 204, 21, uniqueName: "luma-test-hl");
            int ulIndex = doc.AddMarkupAnnotation(0, PdfAnnotationSubtypes.Underline, wordRects, 74, 222, 128, uniqueName: "luma-test-ul");
            int stIndex = doc.AddMarkupAnnotation(0, PdfAnnotationSubtypes.StrikeOut, wordRects, 251, 113, 133, uniqueName: "luma-test-st");
            int noteIndex = doc.AddTextNoteAnnotation(0, 0.25, 0.25, 96, 165, 250, "测试便签批注：信号与系统", uniqueName: "luma-test-note");
            if (hlIndex < 0 || ulIndex < 0 || stIndex < 0 || noteIndex < 0)
                throw new Exception($"Annotation creation returned invalid index: hl={hlIndex}, ul={ulIndex}, st={stIndex}, note={noteIndex}");

            byte[] withAnnots = doc.RenderPage(0, w, h, darkMode: false, showAnnotations: true);
            byte[] hiddenAnnots = doc.RenderPage(0, w, h, darkMode: false, showAnnotations: false);

            if (!hiddenAnnots.AsSpan().SequenceEqual(baselineRender))
                throw new Exception("showAnnotations: false render differed from baseline un-annotated render.");

            int changedPixels = 0;
            for (int i = 0; i + 3 < withAnnots.Length; i += 4)
            {
                if (withAnnots[i] != baselineRender[i] ||
                    withAnnots[i + 1] != baselineRender[i + 1] ||
                    withAnnots[i + 2] != baselineRender[i + 2])
                {
                    changedPixels++;
                }
            }
            if (changedPixels < 100)
                throw new Exception($"Expected >= 100 rendered pixels changed by annotations, got {changedPixels}");

            Console.WriteLine($"PASS [1/5] Create 4 annotations (changedPixels={changedPixels}) & showAnnotations toggle parity");

            List<PdfPageAnnotation> all = doc.GetAllAnnotations();
            if (all.Count != 4)
                throw new Exception($"Expected 4 annotations in GetAllAnnotations, got {all.Count}");
            if (!all.Any(a => a.Subtype == PdfAnnotationSubtypes.Highlight && !string.IsNullOrWhiteSpace(a.QuotedText)))
                throw new Exception("Expected QuotedText extracted on highlight annotation.");
            string[] expectedNms = ["luma-test-hl", "luma-test-ul", "luma-test-st", "luma-test-note"];
            foreach (string nm in expectedNms)
            {
                if (!all.Any(a => a.UniqueName == nm))
                    throw new Exception($"Expected annotation UniqueName (/NM) '{nm}' in GetAllAnnotations.");
            }

            if (!doc.UpdateAnnotation(0, hlIndex, "重点公式备注", (96, 165, 250)))
                throw new Exception("UpdateAnnotation failed.");

            doc.SaveTo(tempPdf);
            Console.WriteLine("PASS [2/5] GetAllAnnotations (4 items + QuotedText + /NM UniqueName), UpdateAnnotation, and in-place SaveTo");
        }

        using (var reopened = new PdfiumDocument(tempPdf))
        {
            List<PdfPageAnnotation> persisted = reopened.GetAllAnnotations();
            if (persisted.Count != 4)
                throw new Exception($"Expected 4 persisted annotations after reopen, got {persisted.Count}");

            PdfPageAnnotation? editedHl = persisted.FirstOrDefault(a =>
                a.Subtype == PdfAnnotationSubtypes.Highlight &&
                a.UniqueName == "luma-test-hl" &&
                a.Contents == "重点公式备注" &&
                a.ColorR == 96 && a.ColorG == 165 && a.ColorB == 250);
            if (editedHl is null)
                throw new Exception("Updated highlight contents, color, or /NM UniqueName did not persist across SaveTo/reopen.");

            PdfPageAnnotation? note = persisted.FirstOrDefault(a =>
                a.Subtype == PdfAnnotationSubtypes.Text &&
                a.UniqueName == "luma-test-note" &&
                a.Contents.Contains("测试便签批注", StringComparison.Ordinal));
            if (note is null)
                throw new Exception("Sticky note Chinese contents or /NM UniqueName did not persist across SaveTo/reopen.");

            Console.WriteLine("PASS [3/5] Persistence verified across SaveTo + fresh PdfiumDocument reopen");

            // Delete index 0 ("luma-test-hl") so subsequent annotations shift indices (1->0, 2->1, 3->2)
            if (!reopened.RemoveAnnotationByUniqueName(0, "luma-test-hl"))
                throw new Exception("RemoveAnnotationByUniqueName failed.");
            reopened.SaveTo(tempPdf);
        }

        using (var afterDelete = new PdfiumDocument(tempPdf))
        {
            List<PdfPageAnnotation> remaining = afterDelete.GetAllAnnotations();
            if (remaining.Count != 3)
                throw new Exception($"Expected 3 annotations after deletion + SaveTo, got {remaining.Count}");
            Console.WriteLine($"PASS [4/5] RemoveAnnotationByUniqueName + SaveTo verified ({remaining.Count} annotations remain)");

            // Verify /NM lookup survives index shifts when updating/removing later annotations, and Undo recreation preserves /NM
            if (!afterDelete.UpdateAnnotationByUniqueName(0, "luma-test-note", "索引偏移后更新的便签", (250, 204, 21)))
                throw new Exception("UpdateAnnotationByUniqueName failed after earlier annotation index shift.");
            if (!afterDelete.RemoveAnnotationByUniqueName(0, "luma-test-st"))
                throw new Exception("RemoveAnnotationByUniqueName('luma-test-st') failed after index shift.");
            int restoredIdx = afterDelete.AddMarkupAnnotation(
                0, PdfAnnotationSubtypes.Highlight, wordRects, 96, 165, 250,
                contents: "重点公式备注", uniqueName: "luma-test-hl");
            if (restoredIdx < 0)
                throw new Exception("Undo recreation of highlight annotation failed.");
            afterDelete.SaveTo(tempPdf);
        }

        using (var afterUndo = new PdfiumDocument(tempPdf))
        {
            List<PdfPageAnnotation> finalAnnots = afterUndo.GetAllAnnotations();
            if (finalAnnots.Count != 3)
                throw new Exception($"Expected 3 annotations after /NM update + delete + undo-restore, got {finalAnnots.Count}");
            if (finalAnnots.Any(a => a.UniqueName == "luma-test-st"))
                throw new Exception("Deleted 'luma-test-st' annotation should not be present.");
            if (!finalAnnots.Any(a => a.UniqueName == "luma-test-hl" && a.Contents == "重点公式备注" && a.ColorR == 96))
                throw new Exception("Undo-restored 'luma-test-hl' annotation missing or mismatched.");
            if (!finalAnnots.Any(a => a.UniqueName == "luma-test-note" && a.Contents == "索引偏移后更新的便签" && a.ColorR == 250))
                throw new Exception("Updated 'luma-test-note' annotation missing or mismatched after index shift.");
            Console.WriteLine("PASS [5/5] /NM-based Undo/Redo resilience across index shifts & SaveTo verified");
        }

        return 0;
    }
    finally
    {
        try
        {
            if (File.Exists(tempPdf))
                File.Delete(tempPdf);
        }
        catch { }
    }
}

static int RunSearchVerification()
{
    string samplePdf = Path.GetFullPath("samples/feasibility-sample.pdf");
    if (!File.Exists(samplePdf))
        throw new FileNotFoundException("Sample PDF not found.", samplePdf);

    // 1. Case sensitivity & whole-word matching + snippet parts + bounds on English sample PDF
    using (var doc = new PdfiumDocument(samplePdf))
    {
        if (!doc.HasExtractableText())
            throw new Exception("Expected HasExtractableText() == true on sample vector-text PDF.");

        PdfPageInteractiveData p0 = doc.GetPageInteractiveData(0);
        string fullText = p0.ExtractAllText();
        string? candidateWord = fullText
            .Split(new[] { ' ', '\r', '\n', '\t', '.', ',', ';', ':', '(', ')', '/' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(w => w.Length >= 4 && w.All(c => char.IsAsciiLetter(c)) && w.Any(char.IsUpper));
        if (string.IsNullOrEmpty(candidateWord))
            throw new Exception("Could not find a suitable ASCII mixed-case word in feasibility-sample.pdf.");

        string lower = candidateWord.ToLowerInvariant();
        string upper = candidateWord.ToUpperInvariant();

        List<PdfSearchMatch> insensitive = doc.SearchDocument(lower, matchCase: false, matchWholeWord: false);
        List<PdfSearchMatch> sensitiveExact = doc.SearchDocument(candidateWord, matchCase: true, matchWholeWord: false);
        List<PdfSearchMatch> sensitiveUpper = doc.SearchDocument(upper, matchCase: true, matchWholeWord: false);
        if (insensitive.Count == 0 || sensitiveExact.Count == 0)
            throw new Exception($"Expected hits for '{candidateWord}' (insensitive={insensitive.Count}, exact={sensitiveExact.Count}).");
        if (insensitive.Count < sensitiveExact.Count)
            throw new Exception($"Case-insensitive hits ({insensitive.Count}) < case-sensitive hits ({sensitiveExact.Count}).");
        if (sensitiveUpper.Count >= insensitive.Count && !fullText.Contains(upper, StringComparison.Ordinal))
            throw new Exception($"Expected uppercase '{upper}' with matchCase=true to return fewer hits than insensitive search.");

        PdfSearchMatch first = sensitiveExact[0];
        if (first.Bounds.IsEmpty ||
            !string.Equals(first.SnippetMatch, candidateWord, StringComparison.Ordinal) ||
            first.MatchNumberLabel != "#1")
        {
            throw new Exception($"Invalid snippet parts or bounds on sample match: match='{first.SnippetMatch}', boundsEmpty={first.Bounds.IsEmpty}.");
        }

        string stem = candidateWord[..3];
        List<PdfSearchMatch> partialHits = doc.SearchDocument(stem, matchCase: false, matchWholeWord: false);
        List<PdfSearchMatch> wholeHits = doc.SearchDocument(stem, matchCase: false, matchWholeWord: true);
        if (partialHits.Count <= wholeHits.Count)
            throw new Exception($"Expected partial stem '{stem}' hits ({partialHits.Count}) > whole-word hits ({wholeHits.Count}).");

        Console.WriteLine($"PASS [1/4] Case-sensitivity & whole-word search on '{candidateWord}' / '{stem}' (insensitive={insensitive.Count}, exact={sensitiveExact.Count}, partial={partialHits.Count}, whole={wholeHits.Count})");
    }

    // 2. Vector-only non-text PDF detection (HasExtractableText == false, 0 search results)
    string blankPdf = Path.Combine(Path.GetTempPath(), $"luma-notext-verify-{Guid.NewGuid():N}.pdf");
    try
    {
        WriteVectorOnlyBlankPdf(blankPdf);
        using var noTextDoc = new PdfiumDocument(blankPdf);
        if (noTextDoc.HasExtractableText())
            throw new Exception("Expected HasExtractableText() == false on text-free vector PDF.");
        List<PdfSearchMatch> noTextHits = noTextDoc.SearchDocument("PDF");
        if (noTextHits.Count != 0)
            throw new Exception($"Expected 0 hits on text-free PDF, got {noTextHits.Count}.");

        Console.WriteLine("PASS [2/4] Text-free PDF detected cleanly (HasExtractableText == false, 0 search hits)");
    }
    finally
    {
        try
        {
            if (File.Exists(blankPdf))
                File.Delete(blankPdf);
        }
        catch { }
    }

    // 3. CJK snippet split & highlight integrity on Chinese LaTeX sample PDF (or optional LUMAPDF_TEST_CJK_PDF)
    string? customZhPdf = Environment.GetEnvironmentVariable("LUMAPDF_TEST_CJK_PDF");
    string zhPdf = !string.IsNullOrWhiteSpace(customZhPdf) && File.Exists(customZhPdf)
        ? customZhPdf
        : samplePdf;
    {
        using var zhDoc = new PdfiumDocument(zhPdf);
        if (!zhDoc.HasExtractableText())
            throw new Exception("Expected HasExtractableText() == true on Chinese LaTeX PDF.");
        const string cjkQuery = "光栅化";
        List<PdfSearchMatch> zhMatches = zhDoc.SearchDocument(cjkQuery, matchCase: false, matchWholeWord: false);
        if (zhMatches.Count == 0)
            throw new Exception($"Expected CJK hits for '{cjkQuery}'.");
        PdfSearchMatch m0 = zhMatches[0];
        if (!string.Equals(m0.SnippetMatch, cjkQuery, StringComparison.Ordinal) ||
            !string.Equals(string.Concat(m0.SnippetPrefix, m0.SnippetMatch, m0.SnippetSuffix), m0.Snippet, StringComparison.Ordinal) ||
            m0.Bounds.IsEmpty)
        {
            throw new Exception($"Chinese snippet decomposition mismatch: '{m0.Snippet}' vs '{m0.SnippetPrefix}|{m0.SnippetMatch}|{m0.SnippetSuffix}'.");
        }
        Console.WriteLine($"PASS [3/4] CJK search & snippet split on {Path.GetFileName(zhPdf)} ({zhMatches.Count} hits, sample='{m0.Snippet}')");
    }

    // 4. MaxMatches cap and cancellation guard
    using (var doc = new PdfiumDocument(samplePdf))
    {
        List<PdfSearchMatch> capped = doc.SearchDocument("a", matchCase: false, matchWholeWord: false, maxMatches: 3);
        if (capped.Count > 3)
            throw new Exception($"maxMatches cap failed: expected <= 3, got {capped.Count}.");
        List<PdfSearchMatch> cancelled = doc.SearchDocument("the", shouldCancel: () => true);
        if (cancelled.Count != 0)
            throw new Exception("Cancelled SearchDocument returned non-zero matches.");

        Console.WriteLine($"PASS [4/4] maxMatches cap (capped={capped.Count}) & cancellation verified");
    }

    return 0;
}

static void WriteVectorOnlyBlankPdf(string path)
{
    using var ms = new MemoryStream();
    void WriteAscii(string s)
    {
        byte[] bytes = System.Text.Encoding.ASCII.GetBytes(s);
        ms.Write(bytes, 0, bytes.Length);
    }

    WriteAscii("%PDF-1.4\n");
    var offsets = new List<long> { 0 };

    offsets.Add(ms.Position);
    WriteAscii("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

    offsets.Add(ms.Position);
    WriteAscii("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");

    offsets.Add(ms.Position);
    WriteAscii("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R >>\nendobj\n");

    const string streamBody = "50 700 100 40 re\nf\n";
    offsets.Add(ms.Position);
    WriteAscii($"4 0 obj\n<< /Length {streamBody.Length} >>\nstream\n{streamBody}endstream\nendobj\n");

    long xrefPos = ms.Position;
    WriteAscii($"xref\n0 {offsets.Count}\n");
    WriteAscii("0000000000 65535 f \n");
    for (int i = 1; i < offsets.Count; i++)
        WriteAscii($"{offsets[i]:0000000000} 00000 n \n");

    WriteAscii($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
    File.WriteAllBytes(path, ms.ToArray());
}
