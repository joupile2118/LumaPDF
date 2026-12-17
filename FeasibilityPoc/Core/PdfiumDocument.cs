using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace FeasibilityPoc.Core;

/// <summary>
/// Minimal, self-contained PDFium wrapper for the feasibility prototype.
///
/// PDFium is process-global and NOT thread-safe (see public/fpdfview.h). Every
/// call is therefore serialized behind <see cref="Gate"/>. The UI thread never
/// calls into this class directly: metadata/render work is dispatched to the
/// thread pool, and PDFium itself takes roughly 10-100 ms for a page render.
/// </summary>
public sealed class PdfiumDocument : IDisposable
{
    private const int FPDFBitmap_BGRA = 4;
    private const int FPDF_ANNOT = 0x01;
    private const int FPDF_RENDER_LIMITEDIMAGECACHE = 0x200;
    private const int FPDF_RENDER_TOBECONTINUED = 1;
    private const int FPDF_RENDER_FAILED = 3;
    private const int MaxVirtualPageDimension = 65_536;
    private const long MaxWholePagePixels = 120_000_000;
    private const long MaxTilePixels = 28_000_000;
    private const int NormDeviceScale = 100_000;
    private const uint PdfActionGoTo = 1;
    private const uint PdfActionUri = 3;
    private const uint PdfDestViewFitH = 3;
    private const uint PdfDestViewFitR = 5;
    private const uint PdfDestViewFitBH = 7;
    private const uint FpdfMatchCase = 0x00000001;
    private const uint FpdfMatchWholeWord = 0x00000002;
    private const int FpdfAnnotLink = 2;
    private const int FpdfAnnotPopup = 16;
    private const int FpdfAnnotWidget = 20;
    private const int FpdfAnnotFlagHidden = 1 << 1;
    private const int FpdfAnnotFlagPrint = 1 << 2;
    private const int FpdfAnnotColorTypeColor = 0;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int WriteBlockDelegate(IntPtr self, IntPtr data, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct FpdfFileWrite
    {
        public int Version;
        public IntPtr WriteBlock;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NeedToPauseNowDelegate(IntPtr pausePtr);

    [StructLayout(LayoutKind.Sequential)]
    private struct IfsdkPause
    {
        public int Version;
        public IntPtr NeedToPauseNow;
        public IntPtr User;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FsSizeF
    {
        public float Width;
        public float Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FsRectF
    {
        public float Left;
        public float Top;
        public float Right;
        public float Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FsQuadPointsF
    {
        public float X1;
        public float Y1;
        public float X2;
        public float Y2;
        public float X3;
        public float Y3;
        public float X4;
        public float Y4;
    }

    private static readonly object Gate = new();
    private static readonly NeedToPauseNowDelegate s_pauseCallback = OnNeedToPauseNow;
    private static readonly IntPtr s_pauseCallbackPtr = Marshal.GetFunctionPointerForDelegate(s_pauseCallback);
    private static readonly WriteBlockDelegate s_writeBlockCallback = OnWriteBlock;
    private static readonly IntPtr s_writeBlockPtr = Marshal.GetFunctionPointerForDelegate(s_writeBlockCallback);
    [ThreadStatic]
    private static Func<bool>? t_shouldCancel;
    [ThreadStatic]
    private static Stream? t_saveStream;
    private static bool s_initialized;

    private readonly string? _password;
    private IntPtr _document;
    private bool _disposed;

    public string FilePath { get; private set; }
    public IReadOnlyList<PdfPageInfo> Pages { get; private set; } = Array.Empty<PdfPageInfo>();
    public IReadOnlyList<PdfOutlineNode> Outline { get; private set; } = Array.Empty<PdfOutlineNode>();
    public int OutlineNodeCount { get; private set; }
    public PdfOutlineSource OutlineSource { get; private set; }
    public PdfDocumentMetadata Metadata { get; private set; } = new();
    public int PageCount => Pages.Count;

    public PdfiumDocument(string filePath, string? password = null)
    {
        FilePath = filePath;
        _password = password;
        lock (Gate)
        {
            EnsureInitialized();
            _document = FPDF_LoadDocument(filePath, string.IsNullOrEmpty(password) ? null : password);
            if (_document == IntPtr.Zero)
            {
                int error = (int)FPDF_GetLastError();
                throw new PdfiumException(DescribeError(error), error);
            }

            try
            {
                Pages = ReadPageGraph();
                Outline = ReadOutline();
                Metadata = ReadDocumentMetadata();
            }
            catch
            {
                FPDF_CloseDocument(_document);
                _document = IntPtr.Zero;
                throw;
            }
        }
    }

    /// <summary>
    /// Rasterizes a page into an opaque BGRA8 buffer. When <paramref name="darkMode"/>
    /// is set, a hue-preserving luminance inversion (invert + 180° hue rotation) is
    /// applied in the worker thread. This is intentionally CPU-side in the prototype;
    /// the product design moves this transform into a GPU pixel shader.
    /// </summary>
    public byte[] RenderPage(int pageIndex, int pixelWidth, int pixelHeight, bool darkMode, bool showAnnotations = true)
        => RenderRegion(pageIndex, pixelWidth, pixelHeight, 0, 0, pixelWidth, pixelHeight, darkMode, showAnnotations);

    /// <summary>
    /// Renders a single tile of a page laid out at <paramref name="pagePixelWidth"/> x
    /// <paramref name="pagePixelHeight"/>. The page is laid out once in virtual pixel
    /// space; PDFium clips the draw to the tile-sized target bitmap. This is the same
    /// primitive the production design uses for progressive, cancellable rendering.
    /// </summary>
    public byte[] RenderTile(int pageIndex, int pagePixelWidth, int pagePixelHeight,
        int tileX, int tileY, int tileWidth, int tileHeight, bool darkMode, bool showAnnotations = true)
    {
        if (tileX < 0 || tileY < 0 || tileWidth <= 0 || tileHeight <= 0 ||
            tileX + tileWidth > pagePixelWidth || tileY + tileHeight > pagePixelHeight)
            throw new ArgumentOutOfRangeException(nameof(tileX), "Tile is outside of the page.");
        return RenderRegion(pageIndex, pagePixelWidth, pagePixelHeight,
            tileX, tileY, tileWidth, tileHeight, darkMode, showAnnotations);
    }

    /// <summary>
    /// Rasterizes a page into a pooled BGRA8 buffer, checking <paramref name="shouldCancel"/>
    /// before entering PDFium and progressively during rasterization. Returns <c>null</c>
    /// if cancelled.
    /// </summary>
    public PooledPageBitmap? TryRenderPagePooled(
        int pageIndex, int pixelWidth, int pixelHeight, bool darkMode,
        Func<bool>? shouldCancel = null, bool showAnnotations = true)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelWidth));
        if ((long)pixelWidth * pixelHeight > MaxWholePagePixels)
            throw new ArgumentOutOfRangeException(nameof(pixelWidth), "Requested page is unreasonably large.");

        if (shouldCancel?.Invoke() == true)
            return null;

        int stride = checked(pixelWidth * 4);
        int byteLength = checked(stride * pixelHeight);
        byte[] rented = ArrayPool<byte>.Shared.Rent(byteLength);
        try
        {
            if (!RenderIntoBuffer(pageIndex, pixelWidth, pixelHeight, 0, 0, pixelWidth, pixelHeight,
                    darkMode, showAnnotations, rented, byteLength, shouldCancel))
            {
                ArrayPool<byte>.Shared.Return(rented);
                return null;
            }
            return new PooledPageBitmap(rented, byteLength, pixelWidth, pixelHeight);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rented);
            throw;
        }
    }

    /// <summary>
    /// Rasterizes a viewport tile of a page laid out in high-zoom virtual pixel space
    /// (<paramref name="pagePixelWidth"/> x <paramref name="pagePixelHeight"/> up to
    /// <see cref="MaxVirtualPageDimension"/>) into a pooled BGRA8 buffer.
    /// </summary>
    public PooledPageBitmap? TryRenderTilePooled(
        int pageIndex, int pagePixelWidth, int pagePixelHeight,
        int tileX, int tileY, int tileWidth, int tileHeight,
        bool darkMode, Func<bool>? shouldCancel = null, bool showAnnotations = true)
    {
        if (pagePixelWidth <= 0 || pagePixelHeight <= 0 ||
            pagePixelWidth > MaxVirtualPageDimension || pagePixelHeight > MaxVirtualPageDimension)
            throw new ArgumentOutOfRangeException(nameof(pagePixelWidth), "Requested virtual page is unreasonably large.");
        if (tileX < 0 || tileY < 0 || tileWidth <= 0 || tileHeight <= 0 ||
            tileX + tileWidth > pagePixelWidth || tileY + tileHeight > pagePixelHeight)
            throw new ArgumentOutOfRangeException(nameof(tileX), "Tile is outside of the page.");
        if ((long)tileWidth * tileHeight > MaxTilePixels)
            throw new ArgumentOutOfRangeException(nameof(tileWidth), "Requested tile is unreasonably large.");

        if (shouldCancel?.Invoke() == true)
            return null;

        int stride = checked(tileWidth * 4);
        int byteLength = checked(stride * tileHeight);
        byte[] rented = ArrayPool<byte>.Shared.Rent(byteLength);
        try
        {
            if (!RenderIntoBuffer(pageIndex, pagePixelWidth, pagePixelHeight,
                    tileX, tileY, tileWidth, tileHeight,
                    darkMode, showAnnotations, rented, byteLength, shouldCancel))
            {
                ArrayPool<byte>.Shared.Return(rented);
                return null;
            }
            return new PooledPageBitmap(rented, byteLength, tileWidth, tileHeight);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rented);
            throw;
        }
    }

    /// <summary>
    /// Extracts cached text characters/bounds, hyperlinks (internal GoTo + safe external URI),
    /// and non-link annotations with readable <c>/Contents</c> text for one page.
    /// </summary>
    public PdfPageInteractiveData GetPageInteractiveData(int pageIndex)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);
            if (pageIndex < 0 || pageIndex >= PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero)
                return new PdfPageInteractiveData { PageIndex = pageIndex };

            IntPtr textPage = IntPtr.Zero;
            try
            {
                int rotation = FPDFPage_GetRotation(page);
                int inverseRotation = (4 - (rotation & 3)) & 3;
                textPage = FPDFText_LoadPage(page);

                int[] codepoints = Array.Empty<int>();
                PdfNormalizedRect[] charBoxes = Array.Empty<PdfNormalizedRect>();

                if (textPage != IntPtr.Zero)
                {
                    int charCount = Math.Max(0, FPDFText_CountChars(textPage));
                    if (charCount > 0)
                    {
                        codepoints = new int[charCount];
                        charBoxes = new PdfNormalizedRect[charCount];
                        for (int i = 0; i < charCount; i++)
                        {
                            uint u = FPDFText_GetUnicode(textPage, i);
                            codepoints[i] = (int)u;
                            if (u <= 0x20 || u == 0xA0)
                                continue;
                            if (FPDFText_GetLooseCharBox(textPage, i, out FsRectF box) != 0 &&
                                TryPageRectToNormalized(page, inverseRotation, box.Left, box.Top, box.Right, box.Bottom,
                                    out PdfNormalizedRect norm))
                            {
                                charBoxes[i] = norm;
                            }
                        }
                    }
                }

                List<PdfPageLink> links = ReadPageLinksLocked(page, textPage, inverseRotation);
                List<PdfPageAnnotation> annotations = ReadPageAnnotationsLocked(
                    page, pageIndex, inverseRotation, codepoints, charBoxes);

                return new PdfPageInteractiveData
                {
                    PageIndex = pageIndex,
                    Codepoints = codepoints,
                    CharBoxes = charBoxes,
                    Links = links,
                    Annotations = annotations
                };
            }
            finally
            {
                if (textPage != IntPtr.Zero) FPDFText_ClosePage(textPage);
                FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>
    /// Scans all pages for displayable user annotations (markup highlights/underlines/strikeouts,
    /// sticky notes, and comments), reading text snippets when needed.
    /// </summary>
    public List<PdfPageAnnotation> GetAllAnnotations(Func<bool>? shouldCancel = null)
    {
        var results = new List<PdfPageAnnotation>();
        const int BatchSize = 8;

        for (int batchStart = 0; batchStart < PageCount; batchStart += BatchSize)
        {
            if (shouldCancel?.Invoke() == true)
                break;

            int batchEnd = Math.Min(PageCount, batchStart + BatchSize);
            lock (Gate)
            {
                ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);

                for (int pageIndex = batchStart; pageIndex < batchEnd; pageIndex++)
                {
                    if (shouldCancel?.Invoke() == true)
                        break;

                    IntPtr page = FPDF_LoadPage(_document, pageIndex);
                    if (page == IntPtr.Zero) continue;

                    IntPtr textPage = IntPtr.Zero;
                    try
                    {
                        int annotCount = FPDFPage_GetAnnotCount(page);
                        if (annotCount <= 0) continue;

                        bool hasCandidate = false;
                        bool needsText = false;
                        for (int i = 0; i < annotCount; i++)
                        {
                            IntPtr a = FPDFPage_GetAnnot(page, i);
                            if (a == IntPtr.Zero) continue;
                            try
                            {
                                int st = FPDFAnnot_GetSubtype(a);
                                if (st is FpdfAnnotLink or FpdfAnnotPopup or FpdfAnnotWidget)
                                    continue;
                                if ((FPDFAnnot_GetFlags(a) & FpdfAnnotFlagHidden) != 0)
                                    continue;
                                hasCandidate = true;
                                if (st is PdfAnnotationSubtypes.Highlight or PdfAnnotationSubtypes.Underline or
                                    PdfAnnotationSubtypes.Squiggly or PdfAnnotationSubtypes.StrikeOut)
                                {
                                    needsText = true;
                                }
                            }
                            finally
                            {
                                FPDFPage_CloseAnnot(a);
                            }
                        }
                        if (!hasCandidate) continue;

                        int rotation = FPDFPage_GetRotation(page);
                        int inverseRotation = (4 - (rotation & 3)) & 3;
                        int[] codepoints = Array.Empty<int>();
                        PdfNormalizedRect[] charBoxes = Array.Empty<PdfNormalizedRect>();

                        if (needsText)
                        {
                            textPage = FPDFText_LoadPage(page);
                            if (textPage != IntPtr.Zero)
                            {
                                int charCount = Math.Max(0, FPDFText_CountChars(textPage));
                                if (charCount > 0)
                                {
                                    codepoints = new int[charCount];
                                    charBoxes = new PdfNormalizedRect[charCount];
                                    for (int c = 0; c < charCount; c++)
                                    {
                                        uint u = FPDFText_GetUnicode(textPage, c);
                                        codepoints[c] = (int)u;
                                        if (u <= 0x20 || u == 0xA0)
                                            continue;
                                        if (FPDFText_GetLooseCharBox(textPage, c, out FsRectF box) != 0 &&
                                            TryPageRectToNormalized(page, inverseRotation, box.Left, box.Top, box.Right, box.Bottom,
                                                out PdfNormalizedRect norm))
                                        {
                                            charBoxes[c] = norm;
                                        }
                                    }
                                }
                            }
                        }

                        List<PdfPageAnnotation> pageAnnots = ReadPageAnnotationsLocked(
                            page, pageIndex, inverseRotation, codepoints, charBoxes);
                        results.AddRange(pageAnnots);
                    }
                    finally
                    {
                        if (textPage != IntPtr.Zero) FPDFText_ClosePage(textPage);
                        FPDF_ClosePage(page);
                    }
                }
            }
        }

        return results;
    }

    /// <summary>Creates a Highlight / Underline / StrikeOut text-markup annotation on <paramref name="pageIndex"/>.</summary>
    public int AddMarkupAnnotation(
        int pageIndex,
        int subtype,
        IReadOnlyList<PdfNormalizedRect> normRects,
        byte r, byte g, byte b,
        string? contents = null,
        string? author = null,
        string? uniqueName = null)
    {
        if (subtype is not (PdfAnnotationSubtypes.Highlight or PdfAnnotationSubtypes.Underline or
            PdfAnnotationSubtypes.Squiggly or PdfAnnotationSubtypes.StrikeOut))
            throw new ArgumentOutOfRangeException(nameof(subtype));
        if (normRects.Count == 0)
            return -1;

        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);
            if (pageIndex < 0 || pageIndex >= PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero) return -1;

            IntPtr annot = IntPtr.Zero;
            try
            {
                int rotation = FPDFPage_GetRotation(page);
                int inverseRotation = (4 - (rotation & 3)) & 3;
                annot = FPDFPage_CreateAnnot(page, subtype);
                if (annot == IntPtr.Zero) return -1;

                uint alpha = subtype == PdfAnnotationSubtypes.Highlight ? 110u : 235u;
                FPDFAnnot_SetColor(annot, FpdfAnnotColorTypeColor, r, g, b, alpha);
                FPDFAnnot_SetFlags(annot, FpdfAnnotFlagPrint);

                float minX = float.MaxValue, maxX = float.MinValue;
                float minY = float.MaxValue, maxY = float.MinValue;
                int appended = 0;

                for (int i = 0; i < normRects.Count; i++)
                {
                    PdfNormalizedRect nr = normRects[i];
                    if (nr.IsEmpty) continue;
                    if (!TryNormalizedRectToQuadPoints(page, inverseRotation, nr, out FsQuadPointsF qp))
                        continue;

                    if (FPDFAnnot_AppendAttachmentPoints(annot, ref qp) == 0)
                        continue;

                    appended++;
                    minX = Math.Min(minX, Math.Min(Math.Min(qp.X1, qp.X2), Math.Min(qp.X3, qp.X4)));
                    maxX = Math.Max(maxX, Math.Max(Math.Max(qp.X1, qp.X2), Math.Max(qp.X3, qp.X4)));
                    minY = Math.Min(minY, Math.Min(Math.Min(qp.Y1, qp.Y2), Math.Min(qp.Y3, qp.Y4)));
                    maxY = Math.Max(maxY, Math.Max(Math.Max(qp.Y1, qp.Y2), Math.Max(qp.Y3, qp.Y4)));
                }

                if (appended == 0)
                {
                    int abortIdx = FPDFPage_GetAnnotIndex(page, annot);
                    FPDFPage_CloseAnnot(annot);
                    annot = IntPtr.Zero;
                    if (abortIdx >= 0) FPDFPage_RemoveAnnot(page, abortIdx);
                    return -1;
                }

                var overall = new FsRectF { Left = minX, Top = maxY, Right = maxX, Bottom = minY };
                FPDFAnnot_SetRect(annot, ref overall);

                string resolvedAuthor = string.IsNullOrWhiteSpace(author) ? DefaultAuthorName() : author.Trim();
                string resolvedNm = string.IsNullOrWhiteSpace(uniqueName) ? $"luma-{Guid.NewGuid():N}" : uniqueName.Trim();
                FPDFAnnot_SetStringValue(annot, "NM", resolvedNm);
                FPDFAnnot_SetStringValue(annot, "T", resolvedAuthor);
                FPDFAnnot_SetStringValue(annot, "M", FormatPdfDate(DateTimeOffset.Now));
                if (!string.IsNullOrWhiteSpace(contents))
                    FPDFAnnot_SetStringValue(annot, "Contents", contents.Trim());

                return FPDFPage_GetAnnotIndex(page, annot);
            }
            finally
            {
                if (annot != IntPtr.Zero) FPDFPage_CloseAnnot(annot);
                FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>Creates a sticky-note (<c>/Text</c>) annotation at normalized page coordinates.</summary>
    public int AddTextNoteAnnotation(
        int pageIndex,
        double normX,
        double normY,
        byte r, byte g, byte b,
        string contents,
        string? author = null,
        string? uniqueName = null)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);
            if (pageIndex < 0 || pageIndex >= PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero) return -1;

            IntPtr annot = IntPtr.Zero;
            try
            {
                int rotation = FPDFPage_GetRotation(page);
                int inverseRotation = (4 - (rotation & 3)) & 3;
                PdfPageInfo pg = Pages[pageIndex];
                double halfW = Math.Clamp(10.0 / Math.Max(1.0, pg.WidthPoints), 0.010, 0.035);
                double halfH = Math.Clamp(10.0 / Math.Max(1.0, pg.HeightPoints), 0.010, 0.035);
                double cx = Math.Clamp(normX, halfW + 0.005, 1.0 - halfW - 0.005);
                double cy = Math.Clamp(normY, halfH + 0.005, 1.0 - halfH - 0.005);

                var noteRect = new PdfNormalizedRect(
                    (float)(cx - halfW),
                    (float)(cy - halfH),
                    (float)(halfW * 2.0),
                    (float)(halfH * 2.0));

                if (!TryNormalizedRectToQuadPoints(page, inverseRotation, noteRect, out FsQuadPointsF qp))
                    return -1;

                annot = FPDFPage_CreateAnnot(page, PdfAnnotationSubtypes.Text);
                if (annot == IntPtr.Zero) return -1;

                float minX = Math.Min(Math.Min(qp.X1, qp.X2), Math.Min(qp.X3, qp.X4));
                float maxX = Math.Max(Math.Max(qp.X1, qp.X2), Math.Max(qp.X3, qp.X4));
                float minY = Math.Min(Math.Min(qp.Y1, qp.Y2), Math.Min(qp.Y3, qp.Y4));
                float maxY = Math.Max(Math.Max(qp.Y1, qp.Y2), Math.Max(qp.Y3, qp.Y4));
                var fsRect = new FsRectF { Left = minX, Top = maxY, Right = maxX, Bottom = minY };
                FPDFAnnot_SetRect(annot, ref fsRect);
                FPDFAnnot_SetColor(annot, FpdfAnnotColorTypeColor, r, g, b, 255);
                FPDFAnnot_SetFlags(annot, FpdfAnnotFlagPrint);

                string resolvedAuthor = string.IsNullOrWhiteSpace(author) ? DefaultAuthorName() : author.Trim();
                string resolvedNm = string.IsNullOrWhiteSpace(uniqueName) ? $"luma-{Guid.NewGuid():N}" : uniqueName.Trim();
                FPDFAnnot_SetStringValue(annot, "NM", resolvedNm);
                FPDFAnnot_SetStringValue(annot, "T", resolvedAuthor);
                FPDFAnnot_SetStringValue(annot, "M", FormatPdfDate(DateTimeOffset.Now));
                FPDFAnnot_SetStringValue(annot, "Name", "Comment");
                FPDFAnnot_SetStringValue(annot, "Contents", contents?.Trim() ?? string.Empty);

                return FPDFPage_GetAnnotIndex(page, annot);
            }
            finally
            {
                if (annot != IntPtr.Zero) FPDFPage_CloseAnnot(annot);
                FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>Restores a non-markup rectangular annotation (such as FreeText, Square, Circle, Caret, Stamp) during Undo.</summary>
    public int RestoreRectAnnotation(
        int pageIndex,
        int subtype,
        PdfNormalizedRect normBounds,
        byte r, byte g, byte b,
        string? contents,
        string? author,
        string? uniqueName)
    {
        if (normBounds.IsEmpty)
            return -1;

        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);
            if (pageIndex < 0 || pageIndex >= PageCount)
                return -1;

            IntPtr page = FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero) return -1;

            IntPtr annot = IntPtr.Zero;
            try
            {
                int rotation = FPDFPage_GetRotation(page);
                int inverseRotation = (4 - (rotation & 3)) & 3;
                if (!TryNormalizedRectToQuadPoints(page, inverseRotation, normBounds, out FsQuadPointsF qp))
                    return -1;

                annot = FPDFPage_CreateAnnot(page, subtype);
                if (annot == IntPtr.Zero) return -1;

                float minX = Math.Min(Math.Min(qp.X1, qp.X2), Math.Min(qp.X3, qp.X4));
                float maxX = Math.Max(Math.Max(qp.X1, qp.X2), Math.Max(qp.X3, qp.X4));
                float minY = Math.Min(Math.Min(qp.Y1, qp.Y2), Math.Min(qp.Y3, qp.Y4));
                float maxY = Math.Max(Math.Max(qp.Y1, qp.Y2), Math.Max(qp.Y3, qp.Y4));
                var fsRect = new FsRectF { Left = minX, Top = maxY, Right = maxX, Bottom = minY };
                FPDFAnnot_SetRect(annot, ref fsRect);
                FPDFAnnot_SetColor(annot, FpdfAnnotColorTypeColor, r, g, b, 235);
                FPDFAnnot_SetFlags(annot, FpdfAnnotFlagPrint);

                string resolvedNm = string.IsNullOrWhiteSpace(uniqueName) ? $"luma-{Guid.NewGuid():N}" : uniqueName.Trim();
                FPDFAnnot_SetStringValue(annot, "NM", resolvedNm);
                if (!string.IsNullOrWhiteSpace(author))
                    FPDFAnnot_SetStringValue(annot, "T", author.Trim());
                FPDFAnnot_SetStringValue(annot, "M", FormatPdfDate(DateTimeOffset.Now));
                if (!string.IsNullOrWhiteSpace(contents))
                    FPDFAnnot_SetStringValue(annot, "Contents", contents.Trim());

                return FPDFPage_GetAnnotIndex(page, annot);
            }
            finally
            {
                if (annot != IntPtr.Zero) FPDFPage_CloseAnnot(annot);
                FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>Ensures the annotation at <paramref name="annotIndex"/> has a stable <c>/NM</c> unique identifier and returns it.</summary>
    public string EnsureAnnotationUniqueName(int pageIndex, int annotIndex)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);
            if (pageIndex < 0 || pageIndex >= PageCount || annotIndex < 0)
                return string.Empty;

            IntPtr page = FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero) return string.Empty;

            IntPtr annot = IntPtr.Zero;
            try
            {
                if (annotIndex >= FPDFPage_GetAnnotCount(page))
                    return string.Empty;
                annot = FPDFPage_GetAnnot(page, annotIndex);
                if (annot == IntPtr.Zero) return string.Empty;

                string existing = ReadAnnotString(annot, "NM");
                if (!string.IsNullOrWhiteSpace(existing))
                    return existing;

                string generated = $"luma-{Guid.NewGuid():N}";
                FPDFAnnot_SetStringValue(annot, "NM", generated);
                return generated;
            }
            finally
            {
                if (annot != IntPtr.Zero) FPDFPage_CloseAnnot(annot);
                FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>Updates comment contents and/or color on an existing annotation.</summary>
    public bool UpdateAnnotation(
        int pageIndex,
        int annotIndex,
        string? newContents,
        (byte R, byte G, byte B)? newColor = null)
        => UpdateAnnotationByUniqueName(pageIndex, string.Empty, newContents, newColor, annotIndex);

    /// <summary>Updates comment contents and/or color by stable <c>/NM</c> unique name (with optional index fallback).</summary>
    public bool UpdateAnnotationByUniqueName(
        int pageIndex,
        string? uniqueName,
        string? newContents,
        (byte R, byte G, byte B)? newColor = null,
        int fallbackAnnotIndex = -1)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);
            if (pageIndex < 0 || pageIndex >= PageCount)
                return false;

            IntPtr page = FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero) return false;

            IntPtr annot = IntPtr.Zero;
            try
            {
                int count = FPDFPage_GetAnnotCount(page);
                int resolvedIndex = !string.IsNullOrWhiteSpace(uniqueName)
                    ? FindAnnotIndexByUniqueNameLocked(page, count, uniqueName)
                    : -1;
                if (resolvedIndex < 0)
                    resolvedIndex = fallbackAnnotIndex;
                if (resolvedIndex < 0 || resolvedIndex >= count)
                    return false;

                annot = FPDFPage_GetAnnot(page, resolvedIndex);
                if (annot == IntPtr.Zero) return false;

                if (newContents is not null)
                {
                    string normalized = newContents.Replace("\r\n", "\n").Trim();
                    FPDFAnnot_SetStringValue(annot, "Contents", normalized);
                    IntPtr popup = FPDFAnnot_GetLinkedAnnot(annot, "Popup");
                    if (popup != IntPtr.Zero)
                    {
                        try { FPDFAnnot_SetStringValue(popup, "Contents", normalized); }
                        finally { FPDFPage_CloseAnnot(popup); }
                    }
                    FPDFAnnot_SetStringValue(annot, "M", FormatPdfDate(DateTimeOffset.Now));
                }

                if (newColor is (byte cr, byte cg, byte cb))
                {
                    int subtype = FPDFAnnot_GetSubtype(annot);
                    FPDFAnnot_SetAP(annot, 0, IntPtr.Zero);
                    uint alpha = subtype == PdfAnnotationSubtypes.Highlight ? 110u :
                                 (subtype == PdfAnnotationSubtypes.Text ? 255u : 235u);
                    FPDFAnnot_SetColor(annot, FpdfAnnotColorTypeColor, cr, cg, cb, alpha);
                }

                return true;
            }
            finally
            {
                if (annot != IntPtr.Zero) FPDFPage_CloseAnnot(annot);
                FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>Removes an annotation (and any linked Popup annotation) from <paramref name="pageIndex"/>.</summary>
    public bool RemoveAnnotation(int pageIndex, int annotIndex)
        => RemoveAnnotationByUniqueName(pageIndex, string.Empty, annotIndex);

    /// <summary>Removes an annotation by stable <c>/NM</c> unique name (with optional index fallback).</summary>
    public bool RemoveAnnotationByUniqueName(int pageIndex, string? uniqueName, int fallbackAnnotIndex = -1)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);
            if (pageIndex < 0 || pageIndex >= PageCount)
                return false;

            IntPtr page = FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero) return false;

            try
            {
                int count = FPDFPage_GetAnnotCount(page);
                int resolvedIndex = !string.IsNullOrWhiteSpace(uniqueName)
                    ? FindAnnotIndexByUniqueNameLocked(page, count, uniqueName)
                    : -1;
                if (resolvedIndex < 0)
                    resolvedIndex = fallbackAnnotIndex;
                if (resolvedIndex < 0 || resolvedIndex >= count)
                    return false;

                int popupIdx = -1;
                IntPtr annot = FPDFPage_GetAnnot(page, resolvedIndex);
                if (annot != IntPtr.Zero)
                {
                    try
                    {
                        IntPtr popup = FPDFAnnot_GetLinkedAnnot(annot, "Popup");
                        if (popup != IntPtr.Zero)
                        {
                            try { popupIdx = FPDFPage_GetAnnotIndex(page, popup); }
                            finally { FPDFPage_CloseAnnot(popup); }
                        }
                    }
                    finally
                    {
                        FPDFPage_CloseAnnot(annot);
                    }
                }

                if (popupIdx >= 0 && popupIdx != resolvedIndex)
                {
                    int first = Math.Max(resolvedIndex, popupIdx);
                    int second = Math.Min(resolvedIndex, popupIdx);
                    bool ok1 = FPDFPage_RemoveAnnot(page, first) != 0;
                    bool ok2 = FPDFPage_RemoveAnnot(page, second) != 0;
                    return ok1 || ok2;
                }

                return FPDFPage_RemoveAnnot(page, resolvedIndex) != 0;
            }
            finally
            {
                FPDF_ClosePage(page);
            }
        }
    }

    private static int FindAnnotIndexByUniqueNameLocked(IntPtr page, int annotCount, string uniqueName)
    {
        for (int i = annotCount - 1; i >= 0; i--)
        {
            IntPtr candidate = FPDFPage_GetAnnot(page, i);
            if (candidate == IntPtr.Zero) continue;
            try
            {
                string nm = ReadAnnotString(candidate, "NM");
                if (string.Equals(nm, uniqueName, StringComparison.Ordinal))
                    return i;
            }
            finally
            {
                FPDFPage_CloseAnnot(candidate);
            }
        }
        return -1;
    }

    /// <summary>
    /// Saves the document (including created/edited/removed annotations) to <paramref name="destinationPath"/>.
    /// Supports in-place overwrite by staging through a temp file and reopening the PDFium handle.
    /// </summary>
    public void SaveTo(string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("Destination path is empty.", nameof(destinationPath));

        string targetFull = Path.GetFullPath(destinationPath);
        string currentFull = Path.GetFullPath(FilePath);
        bool inPlace = File.Exists(FilePath) &&
                       string.Equals(targetFull, currentFull, StringComparison.OrdinalIgnoreCase);

        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);

            string tempPath = Path.Combine(Path.GetTempPath(), $"luma-pdf-save-{Guid.NewGuid():N}.pdf");
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    t_saveStream = fs;
                    var fw = new FpdfFileWrite
                    {
                        Version = 1,
                        WriteBlock = s_writeBlockPtr
                    };
                    try
                    {
                        int ok = FPDF_SaveAsCopy(_document, ref fw, 0);
                        if (ok == 0)
                            throw new PdfiumException("PDFium 保存文档失败。", (int)FPDF_GetLastError());
                    }
                    finally
                    {
                        t_saveStream = null;
                    }
                    fs.Flush();
                }

                var fi = new FileInfo(tempPath);
                if (!fi.Exists || fi.Length == 0)
                    throw new IOException("保存后的 PDF 文件为空。");

                if (!inPlace)
                {
                    string? dir = Path.GetDirectoryName(targetFull);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    File.Copy(tempPath, targetFull, overwrite: true);
                    return;
                }

                // Release Windows file handle on the source PDF before overwriting in place.
                FPDF_CloseDocument(_document);
                _document = IntPtr.Zero;
                try
                {
                    File.Copy(tempPath, currentFull, overwrite: true);
                }
                finally
                {
                    _document = FPDF_LoadDocument(currentFull, string.IsNullOrEmpty(_password) ? null : _password);
                    if (_document == IntPtr.Zero)
                        throw new PdfiumException(DescribeError((int)FPDF_GetLastError()), (int)FPDF_GetLastError());
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }
    }

    /// <summary>
    /// Searches the entire document for <paramref name="query"/> in reading order and returns
    /// normalized highlight rectangles and surrounding context snippets.
    /// </summary>
    public List<PdfSearchMatch> SearchDocument(
        string query,
        bool matchCase = false,
        bool matchWholeWord = false,
        int maxMatches = 2000,
        Func<bool>? shouldCancel = null)
    {
        var results = new List<PdfSearchMatch>();
        if (string.IsNullOrWhiteSpace(query) || PageCount == 0 || maxMatches <= 0)
            return results;

        uint flags = (matchCase ? FpdfMatchCase : 0u) | (matchWholeWord ? FpdfMatchWholeWord : 0u);
        IntPtr queryPtr = Marshal.StringToHGlobalUni(query);
        ushort[] snippetBuffer = new ushort[256];
        const int BatchSize = 4;

        try
        {
            for (int batchStart = 0; batchStart < PageCount && results.Count < maxMatches; batchStart += BatchSize)
            {
                if (shouldCancel?.Invoke() == true)
                    break;

                int batchEnd = Math.Min(PageCount, batchStart + BatchSize);
                lock (Gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);

                    for (int pageIndex = batchStart; pageIndex < batchEnd && results.Count < maxMatches; pageIndex++)
                    {
                        if (shouldCancel?.Invoke() == true)
                            break;

                        IntPtr page = FPDF_LoadPage(_document, pageIndex);
                        if (page == IntPtr.Zero) continue;

                        IntPtr textPage = IntPtr.Zero;
                        IntPtr sch = IntPtr.Zero;
                        try
                        {
                            textPage = FPDFText_LoadPage(page);
                            if (textPage == IntPtr.Zero) continue;

                            int totalChars = Math.Max(0, FPDFText_CountChars(textPage));
                            if (totalChars == 0) continue;

                            int rotation = FPDFPage_GetRotation(page);
                            int inverseRotation = (4 - (rotation & 3)) & 3;

                            sch = FPDFText_FindStart(textPage, queryPtr, flags, 0);
                            if (sch == IntPtr.Zero) continue;

                            while (results.Count < maxMatches && FPDFText_FindNext(sch) != 0)
                            {
                                if (shouldCancel?.Invoke() == true)
                                    break;

                                int startIdx = FPDFText_GetSchResultIndex(sch);
                                int count = FPDFText_GetSchCount(sch);
                                if (startIdx < 0 || count <= 0) continue;

                                var rects = new List<PdfNormalizedRect>();
                                int rectCount = FPDFText_CountRects(textPage, startIdx, count);
                                for (int r = 0; r < rectCount; r++)
                                {
                                    if (FPDFText_GetRect(textPage, r, out double left, out double top,
                                            out double right, out double bottom) != 0 &&
                                        TryPageRectToNormalized(page, inverseRotation, left, top, right, bottom,
                                            out PdfNormalizedRect norm))
                                    {
                                        rects.Add(norm);
                                    }
                                }

                                if (rects.Count == 0)
                                {
                                    PdfNormalizedRect fallback = default;
                                    for (int c = startIdx; c < startIdx + count && c < totalChars; c++)
                                    {
                                        if (FPDFText_GetLooseCharBox(textPage, c, out FsRectF box) != 0 &&
                                            TryPageRectToNormalized(page, inverseRotation, box.Left, box.Top, box.Right, box.Bottom,
                                                out PdfNormalizedRect charNorm))
                                        {
                                            fallback = PdfNormalizedRect.Union(fallback, charNorm);
                                        }
                                    }
                                    if (!fallback.IsEmpty)
                                        rects.Add(fallback);
                                }

                                PdfNormalizedRect unionBounds = default;
                                for (int r = 0; r < rects.Count; r++)
                                    unionBounds = PdfNormalizedRect.Union(unionBounds, rects[r]);

                                float topNorm = unionBounds.IsEmpty ? 0f : unionBounds.Top;
                                (string prefix, string matchText, string suffix, string fullSnippet) =
                                    ExtractSearchSnippetPartsLocked(textPage, totalChars, startIdx, count, snippetBuffer);

                                results.Add(new PdfSearchMatch
                                {
                                    MatchIndex = results.Count,
                                    PageIndex = pageIndex,
                                    CharIndex = startIdx,
                                    CharCount = count,
                                    Snippet = fullSnippet,
                                    SnippetPrefix = prefix,
                                    SnippetMatch = matchText,
                                    SnippetSuffix = suffix,
                                    NormalizedTop = topNorm,
                                    Bounds = unionBounds,
                                    Rects = rects
                                });
                            }
                        }
                        finally
                        {
                            if (sch != IntPtr.Zero) FPDFText_FindClose(sch);
                            if (textPage != IntPtr.Zero) FPDFText_ClosePage(textPage);
                            FPDF_ClosePage(page);
                        }
                    }
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(queryPtr);
        }

        return results;
    }

    /// <summary>
    /// Probes sampled pages to determine whether this PDF contains an extractable vector text layer
    /// (as opposed to an image-only / scanned PDF).
    /// </summary>
    public bool HasExtractableText(int maxProbePages = 24)
    {
        if (PageCount <= 0 || maxProbePages <= 0)
            return false;

        var probeSet = new HashSet<int>();
        var probePages = new List<int>(Math.Min(PageCount, maxProbePages));
        int headCount = Math.Min(3, PageCount);
        for (int i = 0; i < headCount && probePages.Count < maxProbePages; i++)
        {
            if (probeSet.Add(i))
                probePages.Add(i);
        }

        int remainingBudget = maxProbePages - probePages.Count;
        if (remainingBudget > 0 && PageCount > headCount)
        {
            if (PageCount <= maxProbePages)
            {
                for (int i = headCount; i < PageCount; i++)
                {
                    if (probeSet.Add(i))
                        probePages.Add(i);
                }
            }
            else
            {
                double step = (double)PageCount / remainingBudget;
                for (int k = 0; k < remainingBudget; k++)
                {
                    int idx = Math.Clamp((int)Math.Floor(k * step), 0, PageCount - 1);
                    if (probeSet.Add(idx))
                        probePages.Add(idx);
                }
                if (probeSet.Add(PageCount - 1))
                    probePages.Add(PageCount - 1);
            }
        }

        const int BatchSize = 4;
        for (int batchStart = 0; batchStart < probePages.Count; batchStart += BatchSize)
        {
            int batchEnd = Math.Min(probePages.Count, batchStart + BatchSize);
            lock (Gate)
            {
                ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);

                for (int i = batchStart; i < batchEnd; i++)
                {
                    IntPtr page = FPDF_LoadPage(_document, probePages[i]);
                    if (page == IntPtr.Zero) continue;

                    IntPtr textPage = IntPtr.Zero;
                    try
                    {
                        textPage = FPDFText_LoadPage(page);
                        if (textPage == IntPtr.Zero) continue;

                        int charCount = Math.Max(0, FPDFText_CountChars(textPage));
                        for (int c = 0; c < charCount; c++)
                        {
                            uint u = FPDFText_GetUnicode(textPage, c);
                            if (u > 0x20 && u != 0xA0 && u != 0xFFFE && u != 0xFFFF)
                                return true;
                        }
                    }
                    finally
                    {
                        if (textPage != IntPtr.Zero) FPDFText_ClosePage(textPage);
                        FPDF_ClosePage(page);
                    }
                }
            }
        }

        return false;
    }

    private byte[] RenderRegion(int pageIndex, int pagePixelWidth, int pagePixelHeight,
        int offsetX, int offsetY, int pixelWidth, int pixelHeight, bool darkMode, bool showAnnotations)
    {
        if (pagePixelWidth <= 0 || pagePixelHeight <= 0 || pixelWidth <= 0 || pixelHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelWidth));
        if (pagePixelWidth > MaxVirtualPageDimension || pagePixelHeight > MaxVirtualPageDimension ||
            (long)pixelWidth * pixelHeight > MaxWholePagePixels)
            throw new ArgumentOutOfRangeException(nameof(pagePixelWidth), "Requested page is unreasonably large.");

        int stride = checked(pixelWidth * 4);
        int byteLength = checked(stride * pixelHeight);
        byte[] pixels = GC.AllocateUninitializedArray<byte>(byteLength);
        RenderIntoBuffer(pageIndex, pagePixelWidth, pagePixelHeight, offsetX, offsetY,
            pixelWidth, pixelHeight, darkMode, showAnnotations, pixels, byteLength, shouldCancel: null);
        return pixels;
    }

    private bool RenderIntoBuffer(int pageIndex, int pagePixelWidth, int pagePixelHeight,
        int offsetX, int offsetY, int pixelWidth, int pixelHeight, bool darkMode, bool showAnnotations,
        byte[] buffer, int byteLength, Func<bool>? shouldCancel)
    {
        int stride = checked(pixelWidth * 4);
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _document == IntPtr.Zero, this);
            if (pageIndex < 0 || pageIndex >= PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));
            if (shouldCancel?.Invoke() == true)
                return false;

            IntPtr page = FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero)
                throw new PdfiumException($"无法加载第 {pageIndex + 1} 页。", (int)FPDF_GetLastError());

            GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            IntPtr bitmap = IntPtr.Zero;
            try
            {
                bitmap = FPDFBitmap_CreateEx(pixelWidth, pixelHeight, FPDFBitmap_BGRA,
                    pin.AddrOfPinnedObject(), stride);

                if (bitmap == IntPtr.Zero)
                    throw new PdfiumException("无法创建 PDFium 位图。", (int)FPDF_GetLastError());

                FPDFBitmap_FillRect(bitmap, 0, 0, pixelWidth, pixelHeight, 0xFFFFFFFF);
                // FPDF_GetPageWidthF/HeightF already return the rotated (display) size.
                // FPDF_RenderPageBitmap still renders the raw page; cancel the page's
                // intrinsic /Rotate with the inverse rotation so the content matches
                // that box. rotate=0 leaves rotated pages sideways; +rotation would
                // rotate them 180° instead.
                int rotation = FPDFPage_GetRotation(page);
                int inverseRotation = (4 - (rotation & 3)) & 3;
                int flags = FPDF_RENDER_LIMITEDIMAGECACHE | (showAnnotations ? FPDF_ANNOT : 0);

                if (shouldCancel is null)
                {
                    FPDF_RenderPageBitmap(bitmap, page, -offsetX, -offsetY, pagePixelWidth, pagePixelHeight,
                        inverseRotation, flags);
                }
                else
                {
                    t_shouldCancel = shouldCancel;
                    var pause = new IfsdkPause { Version = 1, NeedToPauseNow = s_pauseCallbackPtr };
                    int status = FPDF_RenderPageBitmap_Start(
                        bitmap, page, -offsetX, -offsetY, pagePixelWidth, pagePixelHeight,
                        inverseRotation, flags, ref pause);
                    try
                    {
                        while (status == FPDF_RENDER_TOBECONTINUED)
                        {
                            if (shouldCancel())
                                return false;
                            status = FPDF_RenderPage_Continue(page, ref pause);
                        }
                    }
                    finally
                    {
                        FPDF_RenderPage_Close(page);
                        t_shouldCancel = null;
                    }

                    if (shouldCancel())
                        return false;
                    if (status == FPDF_RENDER_FAILED)
                        throw new PdfiumException($"渲染第 {pageIndex + 1} 页失败。", (int)FPDF_GetLastError());
                }
            }
            finally
            {
                if (bitmap != IntPtr.Zero) FPDFBitmap_Destroy(bitmap);
                pin.Free();
                FPDF_ClosePage(page);
            }
        }

        if (shouldCancel?.Invoke() == true)
            return false;

        NormalizeAndTransform(buffer, byteLength, darkMode);
        return true;
    }

    private static int OnNeedToPauseNow(IntPtr _)
    {
        Func<bool>? check = t_shouldCancel;
        return check is not null && check() ? 1 : 0;
    }

    private static int OnWriteBlock(IntPtr _, IntPtr data, uint size)
    {
        Stream? stream = t_saveStream;
        if (stream is null || size == 0) return size == 0 ? 1 : 0;
        int len = checked((int)size);
        byte[] rented = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            Marshal.Copy(data, rented, 0, len);
            stream.Write(rented, 0, len);
            return 1;
        }
        catch
        {
            return 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_document != IntPtr.Zero)
            {
                FPDF_CloseDocument(_document);
                _document = IntPtr.Zero;
            }
        }
    }

    private static void EnsureInitialized()
    {
        if (s_initialized) return;
        FPDF_InitLibrary();
        s_initialized = true;
    }

    private List<PdfPageInfo> ReadPageGraph()
    {
        int count = FPDF_GetPageCount(_document);
        if (count <= 0)
            throw new PdfiumException("PDF 中没有可显示的页面。", (int)FPDF_GetLastError());

        int firstPageRotation = 0;
        IntPtr firstPage = FPDF_LoadPage(_document, 0);
        if (firstPage != IntPtr.Zero)
        {
            try
            {
                firstPageRotation = FPDFPage_GetRotation(firstPage);
            }
            finally
            {
                FPDF_ClosePage(firstPage);
            }
        }

        var result = new List<PdfPageInfo>(count);
        for (int i = 0; i < count; i++)
        {
            if (FPDF_GetPageSizeByIndexF(_document, i, out FsSizeF size) != 0 &&
                float.IsFinite(size.Width) && float.IsFinite(size.Height) &&
                size.Width > 0 && size.Height > 0)
            {
                result.Add(new PdfPageInfo
                {
                    Index = i,
                    WidthPoints = Math.Max(1f, size.Width),
                    HeightPoints = Math.Max(1f, size.Height),
                    Rotation = i == 0 ? firstPageRotation : 0
                });
            }
            else
            {
                result.Add(new PdfPageInfo
                {
                    Index = i,
                    WidthPoints = 612,
                    HeightPoints = 792,
                    Rotation = i == 0 ? firstPageRotation : 0
                });
            }
        }

        return result;
    }

    private List<PdfOutlineNode> ReadOutline()
    {
        var roots = new List<PdfOutlineNode>();
        var visited = new HashSet<IntPtr>();
        int nodeBudget = 20_000;
        int count = 0;

        void Walk(IntPtr parent, List<PdfOutlineNode> siblings, int depth)
        {
            if (depth > 64) return;
            for (IntPtr bookmark = FPDFBookmark_GetFirstChild(_document, parent);
                 bookmark != IntPtr.Zero && nodeBudget > 0;
                 bookmark = FPDFBookmark_GetNextSibling(_document, bookmark))
            {
                if (!visited.Add(bookmark)) break; // malformed documents can contain cycles
                nodeBudget--;

                var node = new PdfOutlineNode
                {
                    Title = ReadBookmarkTitle(bookmark),
                    PageIndex = ResolveBookmarkPage(bookmark, out float? top),
                    Top = top
                };
                siblings.Add(node);
                count++;
                Walk(bookmark, node.Children, depth + 1);
            }
        }

        Walk(IntPtr.Zero, roots, 0);
        if (count > 0)
        {
            PdfOutlineExtractor.BackfillParentTargets(roots);
            OutlineNodeCount = count;
            OutlineSource = PdfOutlineSource.Bookmarks;
            return roots;
        }

        var (fallbackRoots, fallbackCount, fallbackSource) = PdfOutlineExtractor.ExtractFallbackOutline(_document, Pages);
        OutlineNodeCount = fallbackCount;
        OutlineSource = fallbackSource;
        return fallbackRoots;
    }

    private string ReadBookmarkTitle(IntPtr bookmark)
    {
        uint bytes = FPDFBookmark_GetTitle(bookmark, IntPtr.Zero, 0);
        if (bytes <= 2 || bytes > 1_048_576) return "(无标题)";
        IntPtr buffer = Marshal.AllocHGlobal((int)bytes);
        try
        {
            FPDFBookmark_GetTitle(bookmark, buffer, bytes);
            string title = Marshal.PtrToStringUni(buffer, Math.Max(0, (int)bytes / 2 - 1));
            if (string.IsNullOrWhiteSpace(title)) return "(无标题)";
            title = title.Trim();
            return title.Length > 512 ? title[..512] : title;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private int ResolveBookmarkPage(IntPtr bookmark, out float? top)
    {
        top = null;
        IntPtr destination = FPDFBookmark_GetDest(_document, bookmark);
        if (destination == IntPtr.Zero)
        {
            IntPtr action = FPDFBookmark_GetAction(bookmark);
            if (action != IntPtr.Zero && FPDFAction_GetType(action) == 1) // PDFACTION_GOTO
                destination = FPDFAction_GetDest(_document, action);
        }

        if (destination == IntPtr.Zero) return -1;

        int page = FPDFDest_GetDestPageIndex(_document, destination);
        if (page < 0 || page >= Pages.Count) return -1;

        if (FPDFDest_GetLocationInPage(destination, out int hasX, out int hasY, out int hasZoom,
                out float x, out float y, out float zoom) != 0 && hasY != 0)
        {
            top = y;
        }
        else
        {
            top = ResolveDestViewTop(destination);
        }

        return page;
    }

    private static float? ResolveDestViewTop(IntPtr destination)
    {
        float[] viewParams = new float[4];
        uint viewType = FPDFDest_GetView(destination, out uint numParams, viewParams);
        if (viewType == PdfDestViewFitH || viewType == PdfDestViewFitBH)
        {
            if (numParams >= 1 && float.IsFinite(viewParams[0]))
                return viewParams[0];
        }
        else if (viewType == PdfDestViewFitR)
        {
            if (numParams >= 4 && float.IsFinite(viewParams[3]))
                return viewParams[3];
        }
        return null;
    }

    private List<PdfPageLink> ReadPageLinksLocked(IntPtr page, IntPtr textPage, int inverseRotation)
    {
        var links = new List<PdfPageLink>();

        int pos = 0;
        while (FPDFLink_Enumerate(page, ref pos, out IntPtr linkAnnot) != 0 && linkAnnot != IntPtr.Zero)
        {
            var hitRects = new List<PdfNormalizedRect>();
            int quadCount = FPDFLink_CountQuadPoints(linkAnnot);
            for (int q = 0; q < quadCount; q++)
            {
                if (FPDFLink_GetQuadPoints(linkAnnot, q, out FsQuadPointsF qp) != 0 &&
                    TryQuadPointsToNormalized(page, inverseRotation, qp, out PdfNormalizedRect quadRect))
                {
                    hitRects.Add(quadRect);
                }
            }

            PdfNormalizedRect bounds = default;
            for (int r = 0; r < hitRects.Count; r++)
                bounds = PdfNormalizedRect.Union(bounds, hitRects[r]);

            if (bounds.IsEmpty &&
                FPDFLink_GetAnnotRect(linkAnnot, out FsRectF rect) != 0 &&
                TryPageRectToNormalized(page, inverseRotation, rect.Left, rect.Top, rect.Right, rect.Bottom,
                    out PdfNormalizedRect annotNorm))
            {
                bounds = annotNorm;
                hitRects.Add(annotNorm);
            }

            if (bounds.IsEmpty) continue;

            IntPtr dest = FPDFLink_GetDest(_document, linkAnnot);
            IntPtr action = dest == IntPtr.Zero ? FPDFLink_GetAction(linkAnnot) : IntPtr.Zero;
            if (dest == IntPtr.Zero && action != IntPtr.Zero && FPDFAction_GetType(action) == PdfActionGoTo)
                dest = FPDFAction_GetDest(_document, action);

            if (dest != IntPtr.Zero)
            {
                int targetPage = FPDFDest_GetDestPageIndex(_document, dest);
                if (targetPage >= 0 && targetPage < Pages.Count)
                {
                    float? top = null;
                    if (FPDFDest_GetLocationInPage(dest, out _, out int hasY, out _, out _, out float y, out _) != 0 &&
                        hasY != 0 && float.IsFinite(y))
                    {
                        top = y;
                    }
                    else
                    {
                        top = ResolveDestViewTop(dest);
                    }

                    links.Add(new PdfPageLink
                    {
                        Bounds = bounds,
                        HitRects = hitRects,
                        Kind = PdfLinkKind.Internal,
                        TargetPageIndex = targetPage,
                        TargetTop = top,
                        TargetNormalizedTop = ComputeTargetNormalizedTop(targetPage, top)
                    });
                }
            }
            else if (action != IntPtr.Zero && FPDFAction_GetType(action) == PdfActionUri)
            {
                string? uri = ReadActionUri(action);
                if (IsSafeExternalUri(uri))
                {
                    links.Add(new PdfPageLink
                    {
                        Bounds = bounds,
                        HitRects = hitRects,
                        Kind = PdfLinkKind.ExternalUri,
                        Uri = uri
                    });
                }
            }
        }

        if (textPage != IntPtr.Zero)
        {
            IntPtr webLinks = FPDFLink_LoadWebLinks(textPage);
            if (webLinks != IntPtr.Zero)
            {
                try
                {
                    int webCount = FPDFLink_CountWebLinks(webLinks);
                    for (int i = 0; i < webCount; i++)
                    {
                        string? url = ReadWebLinkUrl(webLinks, i);
                        if (!IsSafeExternalUri(url)) continue;

                        int rectCount = FPDFLink_CountRects(webLinks, i);
                        var webRects = new List<PdfNormalizedRect>(Math.Max(0, rectCount));
                        PdfNormalizedRect bounds = default;
                        for (int r = 0; r < rectCount; r++)
                        {
                            if (FPDFLink_GetRect(webLinks, i, r, out double l, out double t, out double right, out double b) != 0 &&
                                TryPageRectToNormalized(page, inverseRotation, l, t, right, b, out PdfNormalizedRect norm))
                            {
                                webRects.Add(norm);
                                bounds = PdfNormalizedRect.Union(bounds, norm);
                            }
                        }

                        if (bounds.IsEmpty) continue;

                        bool overlapsExisting = false;
                        for (int k = 0; k < links.Count; k++)
                        {
                            if (links[k].Bounds.Intersects(bounds))
                            {
                                overlapsExisting = true;
                                break;
                            }
                        }
                        if (overlapsExisting) continue;

                        links.Add(new PdfPageLink
                        {
                            Bounds = bounds,
                            HitRects = webRects,
                            Kind = PdfLinkKind.ExternalUri,
                            Uri = url
                        });
                    }
                }
                finally
                {
                    FPDFLink_CloseWebLinks(webLinks);
                }
            }
        }

        return links;
    }

    private List<PdfPageAnnotation> ReadPageAnnotationsLocked(
        IntPtr page, int pageIndex, int inverseRotation,
        int[] codepoints, PdfNormalizedRect[] charBoxes)
    {
        var annotations = new List<PdfPageAnnotation>();
        int count = FPDFPage_GetAnnotCount(page);
        for (int i = 0; i < count; i++)
        {
            IntPtr annot = FPDFPage_GetAnnot(page, i);
            if (annot == IntPtr.Zero) continue;

            try
            {
                int subtype = FPDFAnnot_GetSubtype(annot);
                if (subtype is FpdfAnnotLink or FpdfAnnotPopup or FpdfAnnotWidget)
                    continue;
                if ((FPDFAnnot_GetFlags(annot) & FpdfAnnotFlagHidden) != 0)
                    continue;

                string contents = ReadAnnotString(annot, "Contents");
                if (string.IsNullOrWhiteSpace(contents))
                {
                    IntPtr popup = FPDFAnnot_GetLinkedAnnot(annot, "Popup");
                    if (popup != IntPtr.Zero)
                    {
                        try { contents = ReadAnnotString(popup, "Contents"); }
                        finally { FPDFPage_CloseAnnot(popup); }
                    }
                }

                bool isDisplayableType = subtype is PdfAnnotationSubtypes.Text or PdfAnnotationSubtypes.FreeText
                    or PdfAnnotationSubtypes.Square or PdfAnnotationSubtypes.Circle
                    or PdfAnnotationSubtypes.Highlight or PdfAnnotationSubtypes.Underline
                    or PdfAnnotationSubtypes.Squiggly or PdfAnnotationSubtypes.StrikeOut
                    or PdfAnnotationSubtypes.Stamp or PdfAnnotationSubtypes.Caret;
                if (!isDisplayableType && string.IsNullOrWhiteSpace(contents))
                    continue;

                var hitRects = new List<PdfNormalizedRect>();
                PdfNormalizedRect bounds = default;

                if (FPDFAnnot_HasAttachmentPoints(annot) != 0)
                {
                    nuint quadCount = FPDFAnnot_CountAttachmentPoints(annot);
                    for (nuint q = 0; q < quadCount; q++)
                    {
                        if (FPDFAnnot_GetAttachmentPoints(annot, q, out FsQuadPointsF qp) != 0 &&
                            TryQuadPointsToNormalized(page, inverseRotation, qp, out PdfNormalizedRect quadRect))
                        {
                            hitRects.Add(quadRect);
                            bounds = PdfNormalizedRect.Union(bounds, quadRect);
                        }
                    }
                }

                if (FPDFAnnot_GetRect(annot, out FsRectF rect) != 0 &&
                    TryPageRectToNormalized(page, inverseRotation, rect.Left, rect.Top, rect.Right, rect.Bottom,
                        out PdfNormalizedRect annotRect))
                {
                    if (bounds.IsEmpty)
                    {
                        bounds = annotRect;
                        hitRects.Add(annotRect);
                    }
                    else
                    {
                        bounds = PdfNormalizedRect.Union(bounds, annotRect);
                    }
                }

                if (bounds.IsEmpty) continue;

                if (subtype == PdfAnnotationSubtypes.Text)
                {
                    float w = Math.Max(bounds.Width, 0.022f);
                    float h = Math.Max(bounds.Height, 0.022f);
                    float left = Math.Clamp(bounds.CenterX - w * 0.5f, 0f, Math.Max(0f, 1f - w));
                    float top = Math.Clamp(bounds.CenterY - h * 0.5f, 0f, Math.Max(0f, 1f - h));
                    bounds = new PdfNormalizedRect(left, top, w, h);
                    if (hitRects.Count == 1)
                        hitRects[0] = bounds;
                }

                (byte cr, byte cg, byte cb, byte ca) = ReadAnnotColor(annot, subtype);
                string author = ReadAnnotString(annot, "T");
                string uniqueName = ReadAnnotString(annot, "NM");
                string quoted = (subtype is PdfAnnotationSubtypes.Highlight or PdfAnnotationSubtypes.Underline
                                 or PdfAnnotationSubtypes.Squiggly or PdfAnnotationSubtypes.StrikeOut) &&
                                codepoints.Length > 0 && hitRects.Count > 0
                    ? ExtractQuotedTextFromBoxes(codepoints, charBoxes, hitRects)
                    : string.Empty;

                annotations.Add(new PdfPageAnnotation
                {
                    PageIndex = pageIndex,
                    AnnotIndex = i,
                    UniqueName = uniqueName,
                    Bounds = bounds,
                    HitRects = hitRects,
                    Subtype = subtype,
                    SubtypeLabel = DescribeAnnotSubtype(subtype),
                    Author = author,
                    Contents = contents,
                    QuotedText = quoted,
                    ColorR = cr,
                    ColorG = cg,
                    ColorB = cb,
                    ColorA = ca
                });
            }
            finally
            {
                FPDFPage_CloseAnnot(annot);
            }
        }

        return annotations;
    }

    private static (byte R, byte G, byte B, byte A) ReadAnnotColor(IntPtr annot, int subtype)
    {
        if (FPDFAnnot_GetColor(annot, FpdfAnnotColorTypeColor, out uint r, out uint g, out uint b, out uint a) != 0 &&
            a > 0)
        {
            return ((byte)Math.Min(r, 255), (byte)Math.Min(g, 255), (byte)Math.Min(b, 255), (byte)Math.Min(a, 255));
        }

        return subtype switch
        {
            PdfAnnotationSubtypes.Underline => (74, 222, 128, 255),
            PdfAnnotationSubtypes.StrikeOut => (251, 113, 133, 255),
            PdfAnnotationSubtypes.Text => (245, 158, 11, 255),
            _ => (250, 204, 21, 255)
        };
    }

    private static string ExtractQuotedTextFromBoxes(
        int[] codepoints, PdfNormalizedRect[] charBoxes, IReadOnlyList<PdfNormalizedRect> hitRects)
    {
        var sb = new StringBuilder(128);
        bool prevSpace = true;

        for (int i = 0; i < charBoxes.Length && i < codepoints.Length; i++)
        {
            PdfNormalizedRect box = charBoxes[i];
            if (box.IsEmpty)
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }

            bool inside = false;
            float cx = box.CenterX;
            float cy = box.CenterY;
            for (int r = 0; r < hitRects.Count; r++)
            {
                if (hitRects[r].Contains(cx, cy, pad: 0.002))
                {
                    inside = true;
                    break;
                }
            }
            if (!inside) continue;

            int cp = codepoints[i];
            if (cp <= 0x20 || cp == 0xA0)
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            if (cp is >= 0xE000 and <= 0xF8FF)
                continue;

            if (Rune.TryCreate(cp, out Rune rune))
                sb.Append(rune.ToString());
            else if (cp is >= 0 and <= char.MaxValue)
                sb.Append((char)cp);
            prevSpace = false;

            if (sb.Length >= 220)
            {
                sb.Append('…');
                break;
            }
        }

        return sb.ToString().Trim();
    }

    private static bool TryNormalizedRectToQuadPoints(
        IntPtr page, int inverseRotation, PdfNormalizedRect nr, out FsQuadPointsF qp)
    {
        qp = default;
        int dLeft = (int)Math.Round(Math.Clamp(nr.Left, 0f, 1f) * NormDeviceScale);
        int dTop = (int)Math.Round(Math.Clamp(nr.Top, 0f, 1f) * NormDeviceScale);
        int dRight = (int)Math.Round(Math.Clamp(nr.Right, 0f, 1f) * NormDeviceScale);
        int dBottom = (int)Math.Round(Math.Clamp(nr.Bottom, 0f, 1f) * NormDeviceScale);

        if (FPDF_DeviceToPage(page, 0, 0, NormDeviceScale, NormDeviceScale, inverseRotation,
                dLeft, dTop, out double x1, out double y1) == 0 ||
            FPDF_DeviceToPage(page, 0, 0, NormDeviceScale, NormDeviceScale, inverseRotation,
                dRight, dTop, out double x2, out double y2) == 0 ||
            FPDF_DeviceToPage(page, 0, 0, NormDeviceScale, NormDeviceScale, inverseRotation,
                dLeft, dBottom, out double x3, out double y3) == 0 ||
            FPDF_DeviceToPage(page, 0, 0, NormDeviceScale, NormDeviceScale, inverseRotation,
                dRight, dBottom, out double x4, out double y4) == 0)
        {
            return false;
        }

        qp = new FsQuadPointsF
        {
            X1 = (float)x1,
            Y1 = (float)y1,
            X2 = (float)x2,
            Y2 = (float)y2,
            X3 = (float)x3,
            Y3 = (float)y3,
            X4 = (float)x4,
            Y4 = (float)y4
        };
        return true;
    }

    private static string DefaultAuthorName()
    {
        string user = Environment.UserName;
        return string.IsNullOrWhiteSpace(user) ? "Luma PDF" : user;
    }

    private static string FormatPdfDate(DateTimeOffset dt)
    {
        TimeSpan offset = dt.Offset;
        char sign = offset < TimeSpan.Zero ? '-' : '+';
        TimeSpan abs = offset.Duration();
        return $"D:{dt:yyyyMMddHHmmss}{sign}{abs.Hours:D2}'{abs.Minutes:D2}'";
    }

    private float ComputeTargetNormalizedTop(int targetPageIndex, float? top)
    {
        if (top is not float y || targetPageIndex < 0 || targetPageIndex >= Pages.Count || !float.IsFinite(y))
            return 0f;
        float height = Pages[targetPageIndex].HeightPoints;
        if (height <= 0f) return 0f;
        float raw = (height - y) / height;
        return Math.Clamp(raw - 0.015f, 0f, 0.92f);
    }

    private string? ReadActionUri(IntPtr action)
    {
        uint bytes = FPDFAction_GetURIPath(_document, action, IntPtr.Zero, 0);
        if (bytes <= 1 || bytes > 16_384) return null;
        IntPtr buffer = Marshal.AllocHGlobal((int)bytes);
        try
        {
            uint written = FPDFAction_GetURIPath(_document, action, buffer, bytes);
            if (written <= 1) return null;
            int len = Math.Clamp((int)written - 1, 0, (int)bytes - 1);
            byte[] utf8 = new byte[len];
            Marshal.Copy(buffer, utf8, 0, len);
            int nul = Array.IndexOf(utf8, (byte)0);
            if (nul >= 0) len = nul;
            string raw = Encoding.UTF8.GetString(utf8, 0, len).Trim();
            return string.IsNullOrEmpty(raw) ? null : raw;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? ReadWebLinkUrl(IntPtr webLinks, int index)
    {
        int units = FPDFLink_GetURL(webLinks, index, null, 0);
        if (units <= 1 || units > 4096) return null;
        ushort[] buffer = new ushort[units];
        int written = FPDFLink_GetURL(webLinks, index, buffer, units);
        if (written <= 1) return null;
        int charLen = Math.Clamp(written - 1, 0, buffer.Length);
        while (charLen > 0 && buffer[charLen - 1] == 0)
            charLen--;
        if (charLen == 0) return null;
        char[] chars = new char[charLen];
        for (int i = 0; i < charLen; i++)
            chars[i] = (char)buffer[i];
        string url = new string(chars).Trim();
        return string.IsNullOrEmpty(url) ? null : url;
    }

    private static string ReadAnnotString(IntPtr annot, string key)
    {
        uint bytes = FPDFAnnot_GetStringValue(annot, key, IntPtr.Zero, 0);
        if (bytes <= 2 || bytes > 1_048_576) return string.Empty;
        IntPtr buffer = Marshal.AllocHGlobal((int)bytes);
        try
        {
            uint written = FPDFAnnot_GetStringValue(annot, key, buffer, bytes);
            if (written <= 2) return string.Empty;
            string text = Marshal.PtrToStringUni(buffer, Math.Max(0, (int)written / 2 - 1));
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private PdfDocumentMetadata ReadDocumentMetadata()
    {
        string rawCreation = ReadDocMetaString("CreationDate");
        string rawMod = ReadDocMetaString("ModDate");
        int fileVersion = 0;
        bool hasVersion = FPDF_GetFileVersion(_document, out fileVersion) != 0 && fileVersion > 0;
        int securityRev = FPDF_GetSecurityHandlerRevision(_document);
        uint permissions = FPDF_GetDocPermissions(_document);

        return new PdfDocumentMetadata
        {
            Title = ReadDocMetaString("Title"),
            Author = ReadDocMetaString("Author"),
            Subject = ReadDocMetaString("Subject"),
            Keywords = ReadDocMetaString("Keywords"),
            Creator = ReadDocMetaString("Creator"),
            Producer = ReadDocMetaString("Producer"),
            RawCreationDate = rawCreation,
            RawModificationDate = rawMod,
            FormattedCreationDate = PdfDateParser.FormatPdfDate(rawCreation),
            FormattedModificationDate = PdfDateParser.FormatPdfDate(rawMod),
            PdfVersionLabel = hasVersion ? $"PDF {fileVersion / 10}.{fileVersion % 10}" : "PDF",
            VersionNumberLabel = hasVersion ? $"{fileVersion / 10}.{fileVersion % 10}" : "-",
            SecurityRevision = securityRev,
            Permissions = permissions
        };
    }

    private string ReadDocMetaString(string tag)
    {
        uint bytes = FPDF_GetMetaText(_document, tag, IntPtr.Zero, 0);
        if (bytes <= 2 || bytes > 1_048_576) return string.Empty;
        IntPtr buffer = Marshal.AllocHGlobal((int)bytes);
        try
        {
            uint written = FPDF_GetMetaText(_document, tag, buffer, bytes);
            if (written <= 2) return string.Empty;
            string text = Marshal.PtrToStringUni(buffer, Math.Max(0, (int)written / 2 - 1));
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool IsSafeExternalUri(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? uri))
            return false;
        return uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
               uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
               uri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase);
    }

    private static string DescribeAnnotSubtype(int subtype) => subtype switch
    {
        1 => "便签批注",
        3 => "自由文本",
        4 => "线条批注",
        5 => "矩形批注",
        6 => "椭圆批注",
        9 => "高亮批注",
        10 => "下划线批注",
        11 => "波浪线批注",
        12 => "删除线批注",
        13 => "图章批注",
        14 => "插入符批注",
        15 => "墨迹批注",
        _ => "批注"
    };

    private static bool TryQuadPointsToNormalized(
        IntPtr page, int inverseRotation, FsQuadPointsF qp, out PdfNormalizedRect normalized)
    {
        double minX = Math.Min(Math.Min(qp.X1, qp.X2), Math.Min(qp.X3, qp.X4));
        double maxX = Math.Max(Math.Max(qp.X1, qp.X2), Math.Max(qp.X3, qp.X4));
        double minY = Math.Min(Math.Min(qp.Y1, qp.Y2), Math.Min(qp.Y3, qp.Y4));
        double maxY = Math.Max(Math.Max(qp.Y1, qp.Y2), Math.Max(qp.Y3, qp.Y4));
        return TryPageRectToNormalized(page, inverseRotation, minX, maxY, maxX, minY, out normalized);
    }

    private static bool TryPageRectToNormalized(
        IntPtr page, int inverseRotation,
        double left, double top, double right, double bottom,
        out PdfNormalizedRect normalized)
    {
        normalized = default;
        if (!double.IsFinite(left) || !double.IsFinite(top) || !double.IsFinite(right) || !double.IsFinite(bottom))
            return false;

        if (FPDF_PageToDevice(page, 0, 0, NormDeviceScale, NormDeviceScale, inverseRotation,
                left, top, out int dx1, out int dy1) == 0 ||
            FPDF_PageToDevice(page, 0, 0, NormDeviceScale, NormDeviceScale, inverseRotation,
                right, bottom, out int dx2, out int dy2) == 0)
        {
            return false;
        }

        float minX = Math.Clamp(Math.Min(dx1, dx2) / (float)NormDeviceScale, 0f, 1f);
        float maxX = Math.Clamp(Math.Max(dx1, dx2) / (float)NormDeviceScale, 0f, 1f);
        float minY = Math.Clamp(Math.Min(dy1, dy2) / (float)NormDeviceScale, 0f, 1f);
        float maxY = Math.Clamp(Math.Max(dy1, dy2) / (float)NormDeviceScale, 0f, 1f);
        float width = maxX - minX;
        float height = maxY - minY;
        if (width <= 0.00005f || height <= 0.00005f)
            return false;

        normalized = new PdfNormalizedRect(minX, minY, width, height);
        return true;
    }

    private static (string Prefix, string MatchText, string Suffix, string FullSnippet) ExtractSearchSnippetPartsLocked(
        IntPtr textPage, int totalChars, int matchStart, int matchCount, ushort[] buffer)
    {
        int ctxStart = Math.Max(0, matchStart - 20);
        int matchEnd = Math.Min(totalChars, matchStart + matchCount);
        int ctxEnd = Math.Min(totalChars, matchEnd + 28);

        string prefixCore = ExtractNormalizedSnippetRangeLocked(
            textPage, ctxStart, matchStart - ctxStart, buffer, trimLeading: true, trimTrailing: false);
        string matchText = ExtractNormalizedSnippetRangeLocked(
            textPage, matchStart, matchEnd - matchStart, buffer, trimLeading: true, trimTrailing: true);
        string suffixCore = ExtractNormalizedSnippetRangeLocked(
            textPage, matchEnd, ctxEnd - matchEnd, buffer, trimLeading: false, trimTrailing: true);

        string prefix = ctxStart > 0
            ? (string.IsNullOrWhiteSpace(prefixCore) ? "…" : "…" + prefixCore)
            : (string.IsNullOrWhiteSpace(prefixCore) ? string.Empty : prefixCore);
        string suffix = ctxEnd < totalChars
            ? (string.IsNullOrWhiteSpace(suffixCore) ? "…" : suffixCore + "…")
            : (string.IsNullOrWhiteSpace(suffixCore) ? string.Empty : suffixCore);
        string full = string.Concat(prefix, matchText, suffix);
        return (prefix, matchText, suffix, full);
    }

    private static string ExtractNormalizedSnippetRangeLocked(
        IntPtr textPage, int start, int count, ushort[] buffer, bool trimLeading, bool trimTrailing)
    {
        int clampedCount = Math.Min(buffer.Length - 2, Math.Max(0, count));
        if (clampedCount <= 0)
            return string.Empty;

        int written = FPDFText_GetText(textPage, start, clampedCount, buffer);
        if (written <= 1)
            return string.Empty;

        int len = Math.Clamp(written - 1, 0, buffer.Length);
        var sb = new StringBuilder(len);
        bool prevSpace = trimLeading;

        for (int i = 0; i < len; i++)
        {
            ushort ch = buffer[i];
            if (ch == 0) continue;
            if (ch is '\r' or '\n' or '\t' or ' ' or 0xA0)
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            if (ch is >= 0xE000 and <= 0xF8FF)
                continue;

            sb.Append((char)ch);
            prevSpace = false;
        }

        if (trimTrailing)
        {
            while (sb.Length > 0 && sb[^1] == ' ')
                sb.Length--;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Makes the BGRA bitmap opaque and optionally applies the prototype dark-page
    /// transform: invert + 180° hue rotation, represented as a per-channel matrix.
    /// </summary>
    private static void NormalizeAndTransform(byte[] pixels, int byteLength, bool darkMode)
    {
        if (!darkMode)
        {
            for (int i = 3; i < byteLength; i += 4)
                pixels[i] = 255;
            return;
        }

        for (int i = 0; i + 3 < byteLength; i += 4)
        {
            int ib = 255 - pixels[i];
            int ig = 255 - pixels[i + 1];
            int ir = 255 - pixels[i + 2];

            // hue-rotate(180deg) applied to the inverted color (CSS filter matrix, Q10 fixed-point).
            int nr = (-588 * ir + 1464 * ig + 148 * ib + 512) >> 10;
            int ng = (436 * ir + 440 * ig + 148 * ib + 512) >> 10;
            int nb = (436 * ir + 1464 * ig - 876 * ib + 512) >> 10;

            pixels[i] = (byte)Math.Clamp(nb, 0, 255);
            pixels[i + 1] = (byte)Math.Clamp(ng, 0, 255);
            pixels[i + 2] = (byte)Math.Clamp(nr, 0, 255);
            pixels[i + 3] = 255;
        }
    }

    private static string DescribeError(int code) => code switch
    {
        2 => "文件不存在或无法打开。",
        3 => "文件不是有效的 PDF，或已损坏。",
        4 => "此 PDF 受密码保护。",
        5 => "此 PDF 使用了不受支持的安全方案。",
        6 => "PDF 页面内容错误。",
        _ => "无法打开此 PDF。"
    };

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_InitLibrary();

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_LoadDocument(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filePath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_CloseDocument(IntPtr document);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_GetPageCount(IntPtr document);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_LoadPage(IntPtr document, int pageIndex);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_ClosePage(IntPtr page);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_GetPageSizeByIndexF(IntPtr document, int pageIndex, out FsSizeF size);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFPage_GetRotation(IntPtr page);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDF_GetLastError();

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr firstScan, int stride);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY,
        int sizeX, int sizeY, int rotate, int flags);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_RenderPageBitmap_Start(IntPtr bitmap, IntPtr page, int startX, int startY,
        int sizeX, int sizeY, int rotate, int flags, ref IfsdkPause pause);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_RenderPage_Continue(IntPtr page, ref IfsdkPause pause);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_RenderPage_Close(IntPtr page);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFBitmap_Destroy(IntPtr bitmap);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFBookmark_GetFirstChild(IntPtr document, IntPtr bookmark);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFBookmark_GetNextSibling(IntPtr document, IntPtr bookmark);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDFBookmark_GetTitle(IntPtr bookmark, IntPtr buffer, uint bufferLength);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFBookmark_GetDest(IntPtr document, IntPtr bookmark);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFBookmark_GetAction(IntPtr bookmark);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDFAction_GetType(IntPtr action);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFAction_GetDest(IntPtr document, IntPtr action);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFDest_GetDestPageIndex(IntPtr document, IntPtr destination);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFDest_GetLocationInPage(IntPtr destination,
        out int hasX, out int hasY, out int hasZoom,
        out float x, out float y, out float zoom);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDFDest_GetView(IntPtr destination, out uint pNumParams, [Out] float[] pParams);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDFAction_GetURIPath(IntPtr document, IntPtr action, IntPtr buffer, uint bufferLength);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_PageToDevice(IntPtr page, int startX, int startY, int sizeX, int sizeY,
        int rotate, double pageX, double pageY, out int deviceX, out int deviceY);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_DeviceToPage(IntPtr page, int startX, int startY, int sizeX, int sizeY,
        int rotate, int deviceX, int deviceY, out double pageX, out double pageY);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFText_LoadPage(IntPtr page);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFText_ClosePage(IntPtr textPage);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_CountChars(IntPtr textPage);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDFText_GetUnicode(IntPtr textPage, int index);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_GetLooseCharBox(IntPtr textPage, int index, out FsRectF rect);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_GetText(IntPtr textPage, int startIndex, int count, [Out] ushort[] result);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_CountRects(IntPtr textPage, int startIndex, int count);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_GetRect(IntPtr textPage, int rectIndex,
        out double left, out double top, out double right, out double bottom);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFText_FindStart(IntPtr textPage, IntPtr findWhat, uint flags, int startIndex);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_FindNext(IntPtr handle);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_GetSchResultIndex(IntPtr handle);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFText_GetSchCount(IntPtr handle);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFText_FindClose(IntPtr handle);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFLink_Enumerate(IntPtr page, ref int startPos, out IntPtr linkAnnot);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFLink_GetAnnotRect(IntPtr linkAnnot, out FsRectF rect);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFLink_CountQuadPoints(IntPtr linkAnnot);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFLink_GetQuadPoints(IntPtr linkAnnot, int quadIndex, out FsQuadPointsF quadPoints);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFLink_GetDest(IntPtr document, IntPtr link);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFLink_GetAction(IntPtr link);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFLink_LoadWebLinks(IntPtr textPage);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFLink_CountWebLinks(IntPtr linkPage);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFLink_GetURL(IntPtr linkPage, int linkIndex, [Out] ushort[]? buffer, int buflen);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFLink_CountRects(IntPtr linkPage, int linkIndex);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFLink_GetRect(IntPtr linkPage, int linkIndex, int rectIndex,
        out double left, out double top, out double right, out double bottom);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFLink_CloseWebLinks(IntPtr linkPage);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFPage_GetAnnotCount(IntPtr page);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFPage_GetAnnot(IntPtr page, int index);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFPage_CreateAnnot(IntPtr page, int subtype);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFPage_GetAnnotIndex(IntPtr page, IntPtr annot);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFPage_CloseAnnot(IntPtr annot);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFPage_RemoveAnnot(IntPtr page, int index);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_GetSubtype(IntPtr annot);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_GetFlags(IntPtr annot);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_SetFlags(IntPtr annot, int flags);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_GetColor(IntPtr annot, int type,
        out uint r, out uint g, out uint b, out uint a);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_SetColor(IntPtr annot, int type,
        uint r, uint g, uint b, uint a);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_SetRect(IntPtr annot, ref FsRectF rect);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_GetRect(IntPtr annot, out FsRectF rect);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_HasAttachmentPoints(IntPtr annot);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint FPDFAnnot_CountAttachmentPoints(IntPtr annot);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_AppendAttachmentPoints(IntPtr annot, ref FsQuadPointsF quadPoints);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_GetAttachmentPoints(IntPtr annot, nuint quadIndex, out FsQuadPointsF quadPoints);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDFAnnot_GetStringValue(IntPtr annot,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string key, IntPtr buffer, uint bufferLength);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_SetStringValue(IntPtr annot,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
        [MarshalAs(UnmanagedType.LPWStr)] string value);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFAnnot_SetAP(IntPtr annot, int appearanceMode, IntPtr value);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFAnnot_GetLinkedAnnot(IntPtr annot,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string key);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_SaveAsCopy(IntPtr document, ref FpdfFileWrite fileWrite, uint flags);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDF_GetMetaText(IntPtr document,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string tag, IntPtr buffer, uint buflen);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_GetFileVersion(IntPtr doc, out int fileVersion);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FPDF_GetDocPermissions(IntPtr document);

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_GetSecurityHandlerRevision(IntPtr document);
}
