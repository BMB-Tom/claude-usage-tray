using static ClaudeUsageTray.Interop.Native;

namespace ClaudeUsageTray.Interop;

/// <summary>
/// Renders the tray icon: an anti-aliased progress ring (session usage) with a gradient arc,
/// drawn into a premultiplied 32-bit DIB. No imaging libraries, ~1 ms per render.
/// </summary>
internal static unsafe class IconRenderer
{
    public readonly record struct Rgb(byte R, byte G, byte B);

    public static int SmallIconSize()
    {
        uint dpi = GetDpiForSystem();
        int s = GetSystemMetricsForDpi(SM_CXSMICON, dpi);
        return s is > 8 and < 256 ? s : 16;
    }

    /// <param name="fraction">0..1 arc fill; negative draws the idle (signed-out) glyph.</param>
    public static nint CreateRingIcon(int size, double fraction, Rgb from, Rgb to, bool lightTaskbar)
    {
        var pixels = new uint[size * size];
        float c = size / 2f;
        float outer = size / 2f - Math.Max(0.6f, size * 0.03f);
        float thick = Math.Max(2.2f, size * 0.17f);
        float inner = outer - thick;
        float mid = (outer + inner) / 2f;
        double sweep = Math.Clamp(fraction, 0, 1) * Math.PI * 2;
        bool idle = fraction < 0;

        // Track colour adapts to the taskbar theme.
        (float tr, float tg, float tb, float ta) = lightTaskbar ? (0f, 0f, 0f, 0.28f) : (1f, 1f, 1f, 0.30f);

        const int ss = 4; // 4x4 supersampling
        float capR = thick / 2f;
        float endAngle = (float)sweep;
        float endX = c + mid * MathF.Sin(endAngle), endY = c - mid * MathF.Cos(endAngle);
        float startX = c, startY = c - mid;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float accR = 0, accG = 0, accB = 0, accA = 0;
                for (int sy = 0; sy < ss; sy++)
                {
                    for (int sx = 0; sx < ss; sx++)
                    {
                        float px = x + (sx + 0.5f) / ss, py = y + (sy + 0.5f) / ss;
                        float dx = px - c, dy = py - c;
                        float r = MathF.Sqrt(dx * dx + dy * dy);

                        if (idle)
                        {
                            if (r <= outer && r >= inner) { Add(ref accR, ref accG, ref accB, ref accA, tr, tg, tb, ta + 0.25f); }
                            else if (r <= thick * 0.55f) { Add(ref accR, ref accG, ref accB, ref accA, tr, tg, tb, 0.75f); }
                            continue;
                        }

                        bool inBand = r >= inner && r <= outer;
                        float ang = MathF.Atan2(dx, -dy);
                        if (ang < 0) ang += MathF.PI * 2;

                        bool onArc = sweep > 0 && ((inBand && ang <= endAngle)
                            || Dist(px, py, startX, startY) <= capR
                            || Dist(px, py, endX, endY) <= capR);

                        if (onArc)
                        {
                            float t = sweep > 0 ? Math.Clamp(ang / (float)sweep, 0, 1) : 0;
                            if (Dist(px, py, startX, startY) <= capR && ang > endAngle) t = 0;
                            float cr = Lerp(from.R, to.R, t) / 255f, cg = Lerp(from.G, to.G, t) / 255f, cb = Lerp(from.B, to.B, t) / 255f;
                            Add(ref accR, ref accG, ref accB, ref accA, cr, cg, cb, 1f);
                        }
                        else if (inBand)
                        {
                            Add(ref accR, ref accG, ref accB, ref accA, tr, tg, tb, ta);
                        }
                    }
                }
                const float n = ss * ss;
                float a = Math.Clamp(accA / n, 0, 1);
                // accumulated colours are already premultiplied by sample alpha
                byte A = (byte)(a * 255 + 0.5f);
                byte R = (byte)Math.Clamp(accR / n * 255 + 0.5f, 0, A);
                byte G = (byte)Math.Clamp(accG / n * 255 + 0.5f, 0, A);
                byte B = (byte)Math.Clamp(accB / n * 255 + 0.5f, 0, A);
                pixels[y * size + x] = (uint)(A << 24 | R << 16 | G << 8 | B);
            }
        }
        return ToHIcon(pixels, size);
    }

    private static void Add(ref float r, ref float g, ref float b, ref float a, float cr, float cg, float cb, float ca)
    {
        ca = Math.Clamp(ca, 0, 1);
        r += cr * ca; g += cg * ca; b += cb * ca; a += ca;
    }

    private static float Dist(float ax, float ay, float bx, float by)
    {
        float dx = ax - bx, dy = ay - by;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static nint ToHIcon(uint[] pixels, int size)
    {
        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = size,
            biHeight = -size, // top-down
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0,
        };
        void* bits;
        nint color = CreateDIBSection(0, &bmi, 0, &bits, 0, 0);
        if (color == 0) return 0;
        fixed (uint* src = pixels)
        {
            Buffer.MemoryCopy(src, bits, pixels.Length * 4L, pixels.Length * 4L);
        }
        int maskBytes = ((size + 15) / 16) * 2 * size;
        var maskData = stackalloc byte[maskBytes];
        new Span<byte>(maskData, maskBytes).Clear();
        nint mask = CreateBitmap(size, size, 1, 1, maskData);

        var info = new ICONINFO { fIcon = 1, hbmMask = mask, hbmColor = color };
        nint icon = CreateIconIndirect(&info);
        DeleteObject(color);
        DeleteObject(mask);
        return icon;
    }
}
