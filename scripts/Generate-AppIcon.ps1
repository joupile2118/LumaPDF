param(
    [string]$AssetsDir = (Join-Path (Split-Path -Parent $PSScriptRoot) "FeasibilityPoc\Assets"),
    [string]$ContactSheetPath = ""
)

$ErrorActionPreference = "Stop"

$csharp = @"
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

public static class FluentIconGenerator
{
    public struct Rgba
    {
        public float R, G, B, A;
        public Rgba(float r, float g, float b, float a)
        {
            R = r; G = g; B = b; A = a;
        }
    }

    private static Rgba Hex(uint rgb, float alpha = 1f)
    {
        return new Rgba(
            ((rgb >> 16) & 0xFF) / 255f,
            ((rgb >> 8) & 0xFF) / 255f,
            (rgb & 0xFF) / 255f,
            alpha);
    }

    private static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }
    private static float Lerp(float a, float b, float t) { return a + (b - a) * t; }
    private static float Smoothstep(float e0, float e1, float x)
    {
        float t = Clamp01((x - e0) / (e1 - e0));
        return t * t * (3f - 2f * t);
    }

    private static Rgba LerpColor(Rgba a, Rgba b, float t)
    {
        t = Clamp01(t);
        return new Rgba(Lerp(a.R, b.R, t), Lerp(a.G, b.G, t), Lerp(a.B, b.B, t), Lerp(a.A, b.A, t));
    }

    private static Rgba BlendOver(Rgba src, Rgba dst)
    {
        float sa = Clamp01(src.A);
        if (sa <= 0.00001f) return dst;
        float outA = sa + dst.A * (1f - sa);
        if (outA <= 0.00001f) return new Rgba(0f, 0f, 0f, 0f);
        float r = (src.R * sa + dst.R * dst.A * (1f - sa)) / outA;
        float g = (src.G * sa + dst.G * dst.A * (1f - sa)) / outA;
        float b = (src.B * sa + dst.B * dst.A * (1f - sa)) / outA;
        return new Rgba(r, g, b, outA);
    }

    private static float SdRoundBox(float px, float py, float x0, float y0, float x1, float y1, float r)
    {
        float cx = (x0 + x1) * 0.5f;
        float cy = (y0 + y1) * 0.5f;
        float hx = (x1 - x0) * 0.5f - r;
        float hy = (y1 - y0) * 0.5f - r;
        float dx = Math.Abs(px - cx) - hx;
        float dy = Math.Abs(py - cy) - hy;
        float ox = dx > 0f ? dx : 0f;
        float oy = dy > 0f ? dy : 0f;
        float inside = Math.Min(Math.Max(dx, dy), 0f);
        return (float)Math.Sqrt(ox * ox + oy * oy) + inside - r;
    }

    // Distance to main document page with a 45-degree chamfer cut at top-right (x - y <= cutLimit).
    private static float SdDocSheet(float px, float py)
    {
        float dBox = SdRoundBox(px, py, 0.230f, 0.165f, 0.835f, 0.885f, 0.088f);
        float dCut = (px - py - 0.515f) * 0.70710678f;
        return Math.Max(dBox, dCut);
    }

    // Distance to top-right folded corner flap matching cutLimit = 0.515.
    private static float SdFoldFlap(float px, float py)
    {
        float dCorner = SdRoundBox(px, py, 0.680f, 0.050f, 0.960f, 0.320f, 0.036f);
        float dCut = (px - py - 0.515f) * 0.70710678f;
        return Math.Max(dCorner, dCut);
    }

    // Smooth 4-point Microsoft Fluent sparkle/astroid star centered at (cx, cy).
    private static float SdFluentSparkle(float px, float py, float cx, float cy, float R)
    {
        float ax = Math.Abs(px - cx);
        float ay = Math.Abs(py - cy);
        float dBox = Math.Max(ax - R, ay - R);
        float dCenter = 0.84f * R;
        float rCut = 0.80f * R;
        float dx = ax - dCenter;
        float dy = ay - dCenter;
        float dCircleInv = rCut - (float)Math.Sqrt(dx * dx + dy * dy);
        return Math.Max(dBox, dCircleInv) - 0.005f;
    }

    private static float Coverage(float sd, float aa)
    {
        return Clamp01(0.5f - sd / aa);
    }

    private static Rgba SampleFluentIcon(float x, float y, float aa, bool smallOpticalSize)
    {
        Rgba col = new Rgba(0f, 0f, 0f, 0f);

        // 1. Layer 1: Back secondary card (multi-tab PDF stack), Fluent Cobalt -> Deep Sapphire
        float dBack = SdRoundBox(x, y, 0.140f, 0.110f, 0.725f, 0.805f, 0.088f);
        float dBackShadow = SdRoundBox(x, y - 0.018f, 0.140f, 0.110f, 0.725f, 0.805f, 0.088f);
        if (dBackShadow < 0.040f)
        {
            float sa = 0.18f * (1f - Smoothstep(-0.01f, 0.040f, dBackShadow));
            col = BlendOver(new Rgba(0.03f, 0.08f, 0.22f, sa), col);
        }

        float backCov = Coverage(dBack, aa);
        if (backCov > 0f)
        {
            float gradT = Clamp01((x - 0.14f) * 0.65f + (y - 0.11f) * 0.90f);
            Rgba backFill = LerpColor(Hex(0x2F84DE), Hex(0x144583), gradT);
            float topRim = Smoothstep(-0.010f, -0.001f, dBack) * Clamp01(1f - (y - 0.11f) / 0.20f);
            backFill = LerpColor(backFill, Hex(0x88C8FF), topRim * 0.35f);
            backFill.A = backCov;
            col = BlendOver(backFill, col);
        }

        // 2. Layer 2: Main frosted document sheet shadow onto back sheet & backdrop
        float dSheet = SdDocSheet(x, y);
        float dSheetShadow = SdDocSheet(x + 0.004f, y - 0.020f);
        if (dSheetShadow < 0.045f)
        {
            float sa = 0.26f * (1f - Smoothstep(-0.012f, 0.045f, dSheetShadow));
            col = BlendOver(new Rgba(0.03f, 0.10f, 0.26f, sa), col);
        }

        float sheetCov = Coverage(dSheet, aa);
        if (sheetCov > 0f)
        {
            float sheetGradT = Clamp01((x - 0.23f) * 0.35f + (y - 0.165f) * 0.95f);
            Rgba sheetCol = LerpColor(Hex(0xFFFFFF), Hex(0xEDF4FF), sheetGradT);
            sheetCol = LerpColor(sheetCol, Hex(0xDDEAFB), Smoothstep(0.60f, 0.90f, y));

            // Soft Luma amber glow halo behind the highlight bar
            float gx = (x - 0.525f) / 0.26f;
            float gy = (y - 0.470f) / 0.11f;
            float halo = (float)Math.Exp(-(gx * gx + gy * gy) * 1.8f);
            sheetCol = BlendOver(new Rgba(0.98f, 0.72f, 0.16f, halo * 0.13f), sheetCol);

            // Crisp Fluent outline + subtle top-left inner sheen so sheet reads clearly on Light Mica
            float borderMask = Smoothstep(-Math.Max(aa * 1.6f, 0.0085f), -0.0005f, dSheet);
            sheetCol = BlendOver(Hex(0xAECBF0, borderMask * 0.62f), sheetCol);
            float innerTopSheen = Smoothstep(-0.018f, -0.004f, dSheet) * Clamp01(1f - (y - 0.165f) / 0.25f);
            sheetCol = BlendOver(Hex(0xFFFFFF, innerTopSheen * 0.55f), sheetCol);

            // Soft fold shadow cast onto the sheet by the folded dog-ear corner
            float dFlapShadow = SdFoldFlap(x + 0.006f, y - 0.016f);
            if (dFlapShadow < 0.026f)
            {
                float fs = 0.18f * (1f - Smoothstep(-0.004f, 0.026f, dFlapShadow));
                sheetCol = BlendOver(new Rgba(0.05f, 0.16f, 0.38f, fs), sheetCol);
            }

            // 3. Structured PDF document lines & luminous "Luma" highlight bar (clipped inside sheet)
            if (!smallOpticalSize)
            {
                float dTitleBar = SdRoundBox(x, y, 0.315f, 0.328f, 0.575f, 0.376f, 0.024f);
                float cTitle = Coverage(dTitleBar, aa);
                if (cTitle > 0f)
                {
                    Rgba titleCol = LerpColor(Hex(0x0078D4), Hex(0x106EBE), Clamp01((x - 0.315f) / 0.26f));
                    titleCol.A = cTitle;
                    sheetCol = BlendOver(titleCol, sheetCol);
                }

                float dLumaBar = SdRoundBox(x, y, 0.315f, 0.436f, 0.735f, 0.502f, 0.032f);
                float cLuma = Coverage(dLumaBar, aa);
                if (cLuma > 0f)
                {
                    float lt = Clamp01((x - 0.315f) / 0.42f);
                    Rgba lumaCol = LerpColor(Hex(0xFDE047), Hex(0xF59E0B), lt);
                    lumaCol.A = cLuma;
                    sheetCol = BlendOver(lumaCol, sheetCol);
                }

                float dLine1 = SdRoundBox(x, y, 0.315f, 0.560f, 0.685f, 0.602f, 0.021f);
                float cLine1 = Coverage(dLine1, aa);
                if (cLine1 > 0f)
                {
                    sheetCol = BlendOver(Hex(0x8BB2DF, cLine1), sheetCol);
                }

                float dLine2 = SdRoundBox(x, y, 0.315f, 0.654f, 0.545f, 0.696f, 0.021f);
                float cLine2 = Coverage(dLine2, aa);
                if (cLine2 > 0f)
                {
                    sheetCol = BlendOver(Hex(0xA6C4E8, cLine2), sheetCol);
                }
            }
            else
            {
                // High-contrast simplified bars for 16px/20px/24px legibility
                float dTitleBar = SdRoundBox(x, y, 0.315f, 0.320f, 0.605f, 0.388f, 0.034f);
                float cTitle = Coverage(dTitleBar, aa);
                if (cTitle > 0f)
                    sheetCol = BlendOver(Hex(0x0078D4, cTitle), sheetCol);

                float dLumaBar = SdRoundBox(x, y, 0.315f, 0.450f, 0.740f, 0.532f, 0.038f);
                float cLuma = Coverage(dLumaBar, aa);
                if (cLuma > 0f)
                {
                    float lt = Clamp01((x - 0.315f) / 0.425f);
                    Rgba lumaCol = LerpColor(Hex(0xFDE047), Hex(0xF59E0B), lt);
                    lumaCol.A = cLuma;
                    sheetCol = BlendOver(lumaCol, sheetCol);
                }

                float dLine1 = SdRoundBox(x, y, 0.315f, 0.600f, 0.560f, 0.665f, 0.032f);
                float cLine1 = Coverage(dLine1, aa);
                if (cLine1 > 0f)
                    sheetCol = BlendOver(Hex(0x7DA7D9, cLine1), sheetCol);
            }

            sheetCol.A = sheetCov;
            col = BlendOver(sheetCol, col);
        }

        // Folded corner flap
        float dFlap = SdFoldFlap(x, y);
        float flapCov = Coverage(dFlap, aa);
        if (flapCov > 0f)
        {
            float ft = Clamp01((x - 0.680f + y - 0.165f) / 0.24f);
            Rgba flapCol = LerpColor(Hex(0x9CD4FF), Hex(0x3B82F6), ft);
            flapCol.A = flapCov;
            col = BlendOver(flapCol, col);
        }

        // 4. Elevated Fluent Jewel Corner Badge + Luma 4-point Sparkle
        float bx0 = smallOpticalSize ? 0.545f : 0.585f;
        float by0 = smallOpticalSize ? 0.555f : 0.595f;
        float bx1 = smallOpticalSize ? 0.905f : 0.896f;
        float by1 = smallOpticalSize ? 0.915f : 0.906f;
        float bRad = smallOpticalSize ? 0.095f : 0.088f;
        float bcx = (bx0 + bx1) * 0.5f;
        float bcy = (by0 + by1) * 0.5f;

        float dBadge = SdRoundBox(x, y, bx0, by0, bx1, by1, bRad);
        float dBadgeShadow = SdRoundBox(x + 0.002f, y - 0.018f, bx0, by0, bx1, by1, bRad);
        if (dBadgeShadow < 0.042f)
        {
            float sa = 0.34f * (1f - Smoothstep(-0.010f, 0.042f, dBadgeShadow));
            col = BlendOver(new Rgba(0.02f, 0.07f, 0.22f, sa), col);
        }

        float badgeCov = Coverage(dBadge, aa);
        if (badgeCov > 0f)
        {
            float bt = Clamp01(((x - bx0) * 0.55f + (y - by0) * 0.75f) / 0.40f);
            Rgba badgeCol = bt < 0.5f
                ? LerpColor(Hex(0x28D2EE), Hex(0x0078D4), bt * 2f)
                : LerpColor(Hex(0x0078D4), Hex(0x1E3A8A), (bt - 0.5f) * 2f);

            // Subtle glossy upper-edge rim on the jewel badge
            float badgeRim = Smoothstep(-Math.Max(aa * 1.4f, 0.007f), -0.0005f, dBadge) *
                             Clamp01(1f - (y - by0) / 0.22f);
            badgeCol = LerpColor(badgeCol, Hex(0xFFFFFF), badgeRim * 0.35f);

            // Crisp white 4-point Luma beacon sparkle inside the badge
            float starR = smallOpticalSize ? 0.118f : 0.090f;
            float dStar = SdFluentSparkle(x, y, bcx, bcy, starR);
            float starCov = Coverage(dStar, aa);
            if (starCov > 0f)
            {
                Rgba starCol = Hex(0xFFFFFF, starCov);
                badgeCol = BlendOver(starCol, badgeCol);
            }

            badgeCol.A = badgeCov;
            col = BlendOver(badgeCol, col);
        }

        return col;
    }

    public static byte[] RenderRgba(int size)
    {
        byte[] rgba = new byte[size * size * 4];
        bool smallOptical = size <= 24;
        int ss = size <= 24 ? 10 : (size <= 64 ? 8 : 6);
        float invSs = 1f / ss;
        float invSsSq = invSs * invSs;
        float aa = Math.Max(0.85f / size, 0.002f);

        for (int py = 0; py < size; py++)
        {
            for (int px = 0; px < size; px++)
            {
                float rAcc = 0f, gAcc = 0f, bAcc = 0f, aAcc = 0f;
                for (int sy = 0; sy < ss; sy++)
                {
                    float y = (py + (sy + 0.5f) * invSs) / size;
                    for (int sx = 0; sx < ss; sx++)
                    {
                        float x = (px + (sx + 0.5f) * invSs) / size;
                        Rgba s = SampleFluentIcon(x, y, aa, smallOptical);
                        float pa = Clamp01(s.A);
                        rAcc += s.R * pa;
                        gAcc += s.G * pa;
                        bAcc += s.B * pa;
                        aAcc += pa;
                    }
                }

                float a = Clamp01(aAcc * invSsSq);
                int idx = (py * size + px) * 4;
                if (a <= 0.0005f)
                {
                    rgba[idx] = 0;
                    rgba[idx + 1] = 0;
                    rgba[idx + 2] = 0;
                    rgba[idx + 3] = 0;
                }
                else
                {
                    float invA = 1f / a;
                    rgba[idx] = (byte)Math.Round(Clamp01(rAcc * invSsSq * invA) * 255f);
                    rgba[idx + 1] = (byte)Math.Round(Clamp01(gAcc * invSsSq * invA) * 255f);
                    rgba[idx + 2] = (byte)Math.Round(Clamp01(bAcc * invSsSq * invA) * 255f);
                    rgba[idx + 3] = (byte)Math.Round(a * 255f);
                }
            }
        }
        return rgba;
    }

    private static uint ComputeCrc32(byte[] type4, byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < type4.Length; i++)
        {
            crc ^= type4[i];
            for (int b = 0; b < 8; b++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
        }
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int b = 0; b < 8; b++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
        }
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint ComputeAdler32(byte[] data)
    {
        const uint Mod = 65521u;
        uint s1 = 1u, s2 = 0u;
        for (int i = 0; i < data.Length; i++)
        {
            s1 += data[i];
            if (s1 >= Mod) s1 -= Mod;
            s2 += s1;
            if (s2 >= Mod) s2 -= Mod;
        }
        return (s2 << 16) | s1;
    }

    private static void WriteUInt32BE(Stream s, uint v)
    {
        s.WriteByte((byte)((v >> 24) & 0xFF));
        s.WriteByte((byte)((v >> 16) & 0xFF));
        s.WriteByte((byte)((v >> 8) & 0xFF));
        s.WriteByte((byte)(v & 0xFF));
    }

    private static void WritePngChunk(Stream s, string type, byte[] payload)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        WriteUInt32BE(s, (uint)payload.Length);
        s.Write(typeBytes, 0, 4);
        if (payload.Length > 0)
            s.Write(payload, 0, payload.Length);
        WriteUInt32BE(s, ComputeCrc32(typeBytes, payload));
    }

    public static byte[] EncodePngRgba(int width, int height, byte[] rgba)
    {
        byte[] raw = new byte[height * (width * 4 + 1)];
        int stride = width * 4;
        for (int y = 0; y < height; y++)
        {
            int dstRow = y * (stride + 1);
            raw[dstRow] = 0; // None filter
            Buffer.BlockCopy(rgba, y * stride, raw, dstRow + 1, stride);
        }

        byte[] idat;
        using (var zlibMs = new MemoryStream())
        {
            zlibMs.WriteByte(0x78);
            zlibMs.WriteByte(0x9C);
            using (var ds = new DeflateStream(zlibMs, CompressionLevel.Optimal, true))
            {
                ds.Write(raw, 0, raw.Length);
            }
            WriteUInt32BE(zlibMs, ComputeAdler32(raw));
            idat = zlibMs.ToArray();
        }

        using (var png = new MemoryStream())
        {
            png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
            using (var ihdr = new MemoryStream())
            {
                WriteUInt32BE(ihdr, (uint)width);
                WriteUInt32BE(ihdr, (uint)height);
                ihdr.WriteByte(8); // bit depth
                ihdr.WriteByte(6); // RGBA
                ihdr.WriteByte(0); // compression
                ihdr.WriteByte(0); // filter
                ihdr.WriteByte(0); // interlace
                WritePngChunk(png, "IHDR", ihdr.ToArray());
            }
            WritePngChunk(png, "IDAT", idat);
            WritePngChunk(png, "IEND", new byte[0]);
            return png.ToArray();
        }
    }

    private static byte[] EncodeDibFrame(int size, byte[] rgba)
    {
        int xorStride = size * 4;
        int andRowBytes = ((size + 31) / 32) * 4;
        int totalBytes = 40 + xorStride * size + andRowBytes * size;
        byte[] dib = new byte[totalBytes];

        using (var bw = new BinaryWriter(new MemoryStream(dib)))
        {
            bw.Write((uint)40);        // biSize
            bw.Write((int)size);       // biWidth
            bw.Write((int)(size * 2)); // biHeight (XOR + AND)
            bw.Write((ushort)1);       // biPlanes
            bw.Write((ushort)32);      // biBitCount
            bw.Write((uint)0);         // biCompression = BI_RGB
            bw.Write((uint)(xorStride * size));
            bw.Write((int)0);
            bw.Write((int)0);
            bw.Write((uint)0);
            bw.Write((uint)0);

            // Bottom-up BGRA pixels
            for (int y = size - 1; y >= 0; y--)
            {
                for (int x = 0; x < size; x++)
                {
                    int src = (y * size + x) * 4;
                    bw.Write(rgba[src + 2]); // B
                    bw.Write(rgba[src + 1]); // G
                    bw.Write(rgba[src]);     // R
                    bw.Write(rgba[src + 3]); // A
                }
            }

            // 1-bit AND mask (bottom-up; 1 where fully transparent)
            for (int y = size - 1; y >= 0; y--)
            {
                for (int colByte = 0; colByte < andRowBytes; colByte++)
                {
                    byte mask = 0;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        int x = colByte * 8 + bit;
                        if (x < size)
                        {
                            byte a = rgba[(y * size + x) * 4 + 3];
                            if (a == 0)
                                mask |= (byte)(1 << (7 - bit));
                        }
                    }
                    bw.Write(mask);
                }
            }
        }
        return dib;
    }

    public static void GenerateAll(string assetsDir, string contactSheetPath)
    {
        Directory.CreateDirectory(assetsDir);

        int[] icoSizes = new int[] { 256, 128, 64, 48, 40, 32, 24, 20, 16 };
        var frames = new List<byte[]>();
        byte[] png256 = null;
        byte[] rgba256 = null, rgba64 = null, rgba32 = null, rgba16 = null;

        for (int i = 0; i < icoSizes.Length; i++)
        {
            int sz = icoSizes[i];
            byte[] rgba = RenderRgba(sz);
            if (sz == 256)
            {
                rgba256 = rgba;
                png256 = EncodePngRgba(256, 256, rgba);
                frames.Add(png256);
            }
            else
            {
                if (sz == 64) rgba64 = rgba;
                else if (sz == 32) rgba32 = rgba;
                else if (sz == 16) rgba16 = rgba;
                frames.Add(EncodeDibFrame(sz, rgba));
            }
        }

        File.WriteAllBytes(Path.Combine(assetsDir, "AppIcon.png"), png256);

        // Write multi-frame Windows .ico
        using (var icoMs = new MemoryStream())
        using (var bw = new BinaryWriter(icoMs))
        {
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)icoSizes.Length);

            int dataOffset = 6 + 16 * icoSizes.Length;
            for (int i = 0; i < icoSizes.Length; i++)
            {
                int sz = icoSizes[i];
                byte[] payload = frames[i];
                bw.Write((byte)(sz >= 256 ? 0 : sz));
                bw.Write((byte)(sz >= 256 ? 0 : sz));
                bw.Write((byte)0);
                bw.Write((byte)0);
                bw.Write((ushort)1);
                bw.Write((ushort)32);
                bw.Write((uint)payload.Length);
                bw.Write((uint)dataOffset);
                dataOffset += payload.Length;
            }
            for (int i = 0; i < frames.Count; i++)
                bw.Write(frames[i]);

            File.WriteAllBytes(Path.Combine(assetsDir, "AppIcon.ico"), icoMs.ToArray());
        }

        // Generate Microsoft Store / MSIX visual asset suite with full alpha preservation
        WriteCenteredPng(Path.Combine(assetsDir, "StoreLogo.png"), 50, 50, 44);
        WriteCenteredPng(Path.Combine(assetsDir, "StoreLogo.scale-200.png"), 100, 100, 88);
        WriteCenteredPng(Path.Combine(assetsDir, "StoreLogo.scale-400.png"), 200, 200, 176);

        WriteCenteredPng(Path.Combine(assetsDir, "Square44x44Logo.png"), 44, 44, 38);
        WriteCenteredPng(Path.Combine(assetsDir, "Square44x44Logo.scale-200.png"), 88, 88, 76);

        int[] targetSizes = new int[] { 16, 24, 32, 48, 256 };
        for (int i = 0; i < targetSizes.Length; i++)
        {
            int tsz = targetSizes[i];
            byte[] tRgba = tsz == 256 ? rgba256 : (tsz == 32 ? rgba32 : (tsz == 16 ? rgba16 : RenderRgba(tsz)));
            byte[] tPng = EncodePngRgba(tsz, tsz, tRgba);
            File.WriteAllBytes(Path.Combine(assetsDir, "Square44x44Logo.targetsize-" + tsz + ".png"), tPng);
            File.WriteAllBytes(Path.Combine(assetsDir, "Square44x44Logo.targetsize-" + tsz + "_altform-unplated.png"), tPng);
        }

        WriteCenteredPng(Path.Combine(assetsDir, "Square150x150Logo.png"), 150, 150, 96);
        WriteCenteredPng(Path.Combine(assetsDir, "Square150x150Logo.scale-200.png"), 300, 300, 192);

        WriteCenteredPng(Path.Combine(assetsDir, "Wide310x150Logo.png"), 310, 150, 96);
        WriteCenteredPng(Path.Combine(assetsDir, "Wide310x150Logo.scale-200.png"), 620, 300, 192);

        WriteCenteredPng(Path.Combine(assetsDir, "Square310x310Logo.png"), 310, 310, 180);

        WriteCenteredPng(Path.Combine(assetsDir, "SplashScreen.png"), 620, 300, 160);
        WriteCenteredPng(Path.Combine(assetsDir, "SplashScreen.scale-200.png"), 1240, 600, 320);

        WriteCenteredPng(Path.Combine(assetsDir, "StoreListingIcon-300x300.png"), 300, 300, 256);

        if (!string.IsNullOrEmpty(contactSheetPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(contactSheetPath));
            int cw = 960;
            int ch = 460;
            byte[] sheet = new byte[cw * ch * 4];

            // Left half: Light Mica #F3F3F3, Right half: Dark Mica #202020
            for (int y = 0; y < ch; y++)
            {
                for (int x = 0; x < cw; x++)
                {
                    int i = (y * cw + x) * 4;
                    bool dark = x >= cw / 2;
                    sheet[i] = dark ? (byte)0x20 : (byte)0xF3;
                    sheet[i + 1] = dark ? (byte)0x20 : (byte)0xF3;
                    sheet[i + 2] = dark ? (byte)0x20 : (byte)0xF3;
                    sheet[i + 3] = 255;
                }
            }

            BlitOver(sheet, cw, ch, 40, 40, rgba256, 256, 1);
            BlitOver(sheet, cw, ch, 326, 48, rgba64, 64, 1);
            BlitOver(sheet, cw, ch, 326, 140, rgba32, 32, 1);
            BlitOver(sheet, cw, ch, 326, 196, rgba16, 16, 1);
            BlitOver(sheet, cw, ch, 40, 312, rgba16, 16, 8);

            BlitOver(sheet, cw, ch, 520, 40, rgba256, 256, 1);
            BlitOver(sheet, cw, ch, 806, 48, rgba64, 64, 1);
            BlitOver(sheet, cw, ch, 806, 140, rgba32, 32, 1);
            BlitOver(sheet, cw, ch, 806, 196, rgba16, 16, 1);
            BlitOver(sheet, cw, ch, 520, 312, rgba16, 16, 8);

            File.WriteAllBytes(contactSheetPath, EncodePngRgba(cw, ch, sheet));
        }
    }

    private static void WriteCenteredPng(string path, int canvasW, int canvasH, int iconSize)
    {
        byte[] src = RenderRgba(iconSize);
        byte[] canvas = new byte[canvasW * canvasH * 4];
        int ox = (canvasW - iconSize) / 2;
        int oy = (canvasH - iconSize) / 2;
        for (int sy = 0; sy < iconSize; sy++)
        {
            int ty = oy + sy;
            if (ty < 0 || ty >= canvasH) continue;
            for (int sx = 0; sx < iconSize; sx++)
            {
                int tx = ox + sx;
                if (tx < 0 || tx >= canvasW) continue;
                int si = (sy * iconSize + sx) * 4;
                int di = (ty * canvasW + tx) * 4;
                canvas[di] = src[si];
                canvas[di + 1] = src[si + 1];
                canvas[di + 2] = src[si + 2];
                canvas[di + 3] = src[si + 3];
            }
        }
        File.WriteAllBytes(path, EncodePngRgba(canvasW, canvasH, canvas));
    }

    private static void BlitOver(byte[] dst, int dw, int dh, int ox, int oy, byte[] src, int sw, int scale)
    {
        for (int sy = 0; sy < sw; sy++)
        {
            for (int sx = 0; sx < sw; sx++)
            {
                int si = (sy * sw + sx) * 4;
                float a = src[si + 3] / 255f;
                if (a <= 0f) continue;
                for (int dy = 0; dy < scale; dy++)
                {
                    int ty = oy + sy * scale + dy;
                    if (ty < 0 || ty >= dh) continue;
                    for (int dx = 0; dx < scale; dx++)
                    {
                        int tx = ox + sx * scale + dx;
                        if (tx < 0 || tx >= dw) continue;
                        int di = (ty * dw + tx) * 4;
                        dst[di]     = (byte)Math.Round(src[si]     * a + dst[di]     * (1f - a));
                        dst[di + 1] = (byte)Math.Round(src[si + 1] * a + dst[di + 1] * (1f - a));
                        dst[di + 2] = (byte)Math.Round(src[si + 2] * a + dst[di + 2] * (1f - a));
                        dst[di + 3] = 255;
                    }
                }
            }
        }
    }
}
"@

Add-Type -TypeDefinition $csharp -Language CSharp
[FluentIconGenerator]::GenerateAll($AssetsDir, $ContactSheetPath)

$svg = @'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">
  <defs>
    <linearGradient id="backSheet" x1="0.14" y1="0.11" x2="0.72" y2="0.80" gradientUnits="objectBoundingBox">
      <stop offset="0%" stop-color="#2F84DE"/>
      <stop offset="100%" stop-color="#144583"/>
    </linearGradient>
    <linearGradient id="mainSheet" x1="0.2" y1="0.1" x2="0.8" y2="0.9" gradientUnits="objectBoundingBox">
      <stop offset="0%" stop-color="#FFFFFF"/>
      <stop offset="65%" stop-color="#EDF4FF"/>
      <stop offset="100%" stop-color="#DDEAFB"/>
    </linearGradient>
    <linearGradient id="foldFlap" x1="0" y1="0" x2="1" y2="1">
      <stop offset="0%" stop-color="#9CD4FF"/>
      <stop offset="100%" stop-color="#3B82F6"/>
    </linearGradient>
    <linearGradient id="lumaBar" x1="0" y1="0" x2="1" y2="0">
      <stop offset="0%" stop-color="#FDE047"/>
      <stop offset="100%" stop-color="#F59E0B"/>
    </linearGradient>
    <linearGradient id="jewelBadge" x1="0" y1="0" x2="1" y2="1">
      <stop offset="0%" stop-color="#28D2EE"/>
      <stop offset="50%" stop-color="#0078D4"/>
      <stop offset="100%" stop-color="#1E3A8A"/>
    </linearGradient>
    <clipPath id="sheetClip">
      <path d="M81,42 L174,42 L214,82 L214,204 Q214,227 191,227 L81,227 Q59,227 59,204 L59,65 Q59,42 81,42 Z"/>
    </clipPath>
  </defs>
  <rect x="36" y="28" width="150" height="178" rx="22" fill="url(#backSheet)"/>
  <g clip-path="url(#sheetClip)">
    <rect x="59" y="42" width="155" height="185" fill="url(#mainSheet)"/>
    <rect x="81" y="84" width="67" height="12" rx="6" fill="#0078D4"/>
    <rect x="81" y="112" width="107" height="17" rx="8" fill="url(#lumaBar)"/>
    <rect x="81" y="143" width="95" height="11" rx="5.5" fill="#8BB2DF"/>
    <rect x="81" y="167" width="59" height="11" rx="5.5" fill="#A6C4E8"/>
  </g>
  <path d="M174,42 L214,82 L183,82 Q174,82 174,73 Z" fill="url(#foldFlap)"/>
  <rect x="151" y="154" width="78" height="78" rx="22" fill="url(#jewelBadge)"/>
  <path d="M190,170 Q192,191 212,193 Q192,195 190,216 Q188,195 168,193 Q188,191 190,170 Z" fill="#FFFFFF"/>
</svg>
'@
Set-Content -Path (Join-Path $AssetsDir "AppIcon.svg") -Value $svg -Encoding UTF8
Write-Host "Generated Fluent AppIcon.ico, AppIcon.png, and AppIcon.svg in $AssetsDir"
