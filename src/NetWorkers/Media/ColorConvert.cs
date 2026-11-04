using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace NetWorkers.Media;

/// <summary>
/// BGRA ↔ NV12 (BT.709, sınırlı aralık) dönüşümleri ve 2:1 küçültme. Her karede çalıştıkları için AVX2 ile yazıldı;
/// AVX2 olmayan işlemcilerde aynı formülü kullanan sayıl yol çalışır. Satır grupları paralel işlenir.
/// </summary>
public static unsafe class ColorConvert
{
    private static readonly int Workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <summary>Satır bloklarını paralel çalıştırır; küçük karelerde iş parçacığı maliyetine girmez.</summary>
    private static void ForRows(int height, int step, Action<int, int> body)
    {
        if (height < 256 || Workers <= 1)
        {
            body(0, height);
            return;
        }
        var blockRows = Math.Max(step, height / Workers / step * step);
        Parallel.For(0, Workers, i =>
        {
            var start = i * blockRows;
            var end = i == Workers - 1 ? height : start + blockRows;
            body(start, end);
        });
    }

    // ------------------------------------------------------------------ BGRA → NV12

    /// <summary>Çift genişlik/yükseklikte NV12 üretir. <paramref name="y"/>: w*h, <paramref name="uv"/>: w*h/2 bayt (satır adımı w).</summary>
    public static void BgraToNv12(byte* bgra, int bgraStride, int width, int height, byte* y, byte* uv)
    {
        ForRows(height, 2, (start, end) =>
        {
            for (var row = start; row < end; row += 2)
            {
                var src0 = bgra + row * bgraStride;
                var src1 = src0 + bgraStride;
                var dstY0 = y + row * width;
                var dstY1 = dstY0 + width;
                var dstUv = uv + row / 2 * width;
                var lumaDone = 0;
                var chromaDone = 0;
                if (Avx2.IsSupported)
                {
                    lumaDone = width & ~31;
                    LumaAvx2(src0, dstY0, lumaDone);
                    LumaAvx2(src1, dstY1, lumaDone);
                    chromaDone = ChromaAvx2(src0, src1, dstUv, width & ~15);
                }
                for (var i = lumaDone; i < width; i++)
                {
                    dstY0[i] = Luma(src0 + i * 4);
                    dstY1[i] = Luma(src1 + i * 4);
                }
                for (var x = chromaDone; x < width; x += 2)
                {
                    int b = src0[x * 4] + src0[x * 4 + 4] + src1[x * 4] + src1[x * 4 + 4];
                    int g = src0[x * 4 + 1] + src0[x * 4 + 5] + src1[x * 4 + 1] + src1[x * 4 + 5];
                    int r = src0[x * 4 + 2] + src0[x * 4 + 6] + src1[x * 4 + 2] + src1[x * 4 + 6];
                    dstUv[x] = (byte)(((-13 * r - 43 * g + 56 * b + 256) >> 9) + 128);
                    dstUv[x + 1] = (byte)(((56 * r - 51 * g - 5 * b + 256) >> 9) + 128);
                }
            }
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Luma(byte* p) => (byte)(((8 * p[0] + 79 * p[1] + 23 * p[2] + 64) >> 7) + 16);

    private static void LumaAvx2(byte* src, byte* dst, int width)
    {
        // pmaddubsw katsayıları 8 bit: Y = (8B + 79G + 23R) / 128 + 16
        var coef = Repeat4(8, 79, 23, 0);
        var ones = Vector256.Create((short)1);
        var round = Vector256.Create(64);
        var offset = Vector256.Create(16);
        var order = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);

        for (var x = 0; x < width; x += 32)
        {
            var p = src + x * 4;
            var a = Avx2.PackSignedSaturate(LumaEight(p, coef, ones, round, offset), LumaEight(p + 32, coef, ones, round, offset));
            var b = Avx2.PackSignedSaturate(LumaEight(p + 64, coef, ones, round, offset), LumaEight(p + 96, coef, ones, round, offset));
            var bytes = Avx2.PackUnsignedSaturate(a, b);
            Avx.Store(dst + x, Avx2.PermuteVar8x32(bytes.AsInt32(), order).AsByte());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> LumaEight(byte* p, Vector256<sbyte> coef, Vector256<short> ones, Vector256<int> round, Vector256<int> offset)
    {
        var m = Avx2.MultiplyAddAdjacent(Avx.LoadVector256(p), coef);
        var s = Avx2.MultiplyAddAdjacent(m, ones);
        return Avx2.Add(Avx2.ShiftRightArithmetic(Avx2.Add(s, round), 7), offset);
    }

    private static Vector256<sbyte> Repeat4(sbyte a, sbyte b, sbyte c, sbyte d) =>
        Vector256.Create(a, b, c, d, a, b, c, d, a, b, c, d, a, b, c, d, a, b, c, d, a, b, c, d, a, b, c, d, a, b, c, d);

    private static int ChromaAvx2(byte* src0, byte* src1, byte* dst, int width)
    {
        var coefU = Repeat4(56, -43, -13, 0);
        var coefV = Repeat4(-5, -51, 56, 0);
        var ones = Vector256.Create((short)1);
        var round = Vector256.Create(128);
        var offset = Vector256.Create(128);

        var x = 0;
        for (; x < width; x += 16)
        {
            var a = ChromaEight(Avx2.Average(Avx.LoadVector256(src0 + x * 4), Avx.LoadVector256(src1 + x * 4)), coefU, coefV, ones, round, offset);
            var b = ChromaEight(Avx2.Average(Avx.LoadVector256(src0 + x * 4 + 32), Avx.LoadVector256(src1 + x * 4 + 32)), coefU, coefV, ones, round, offset);
            var shorts = Avx2.Permute4x64(Avx2.PackSignedSaturate(a, b).AsInt64(), 0b11_01_10_00).AsInt16();
            var bytes = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(shorts, shorts).AsInt64(), 0b11_01_10_00).AsByte();
            Sse2.Store(dst + x, bytes.GetLower());
        }
        return x;
    }

    /// <summary>8 piksel → 4 (U,V) çifti; her değer 32 bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> ChromaEight(Vector256<byte> px, Vector256<sbyte> coefU, Vector256<sbyte> coefV, Vector256<short> ones, Vector256<int> round, Vector256<int> offset)
    {
        var u = Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(px, coefU), ones);
        var v = Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(px, coefV), ones);
        // [u01,u23,v01,v23 | u45,u67,v45,v67] → [u01,v01,u23,v23 | ...]
        var pairs = Avx2.Shuffle(Avx2.HorizontalAdd(u, v), 0b11_01_10_00);
        return Avx2.Add(Avx2.ShiftRightArithmetic(Avx2.Add(pairs, round), 8), offset);
    }

    // ------------------------------------------------------------------ NV12 → BGRA

    /// <summary>Çözücünün NV12 çıktısını BGRA'ya çevirir (alfa 255).</summary>
    public static void Nv12ToBgra(byte* y, int yStride, byte* uv, int uvStride, int width, int height, byte* bgra, int bgraStride)
    {
        ForRows(height, 2, (start, end) =>
        {
            for (var row = start; row < end; row++)
            {
                var srcY = y + row * yStride;
                var srcUv = uv + row / 2 * uvStride;
                var dst = bgra + row * bgraStride;
                var x = 0;
                if (Avx2.IsSupported) x = Nv12RowAvx2(srcY, srcUv, dst, width & ~15);
                for (; x < width; x++)
                {
                    int c = 74 * (srcY[x] - 16);
                    int u = srcUv[x & ~1] - 128;
                    int v = srcUv[(x & ~1) + 1] - 128;
                    dst[x * 4] = Clamp((c + 135 * u + 32) >> 6);
                    dst[x * 4 + 1] = Clamp((c - 14 * u - 34 * v + 32) >> 6);
                    dst[x * 4 + 2] = Clamp((c + 115 * v + 32) >> 6);
                    dst[x * 4 + 3] = 255;
                }
            }
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);

    private static int Nv12RowAvx2(byte* srcY, byte* srcUv, byte* dst, int width)
    {
        var y16 = Vector256.Create((short)16);
        var c128 = Vector256.Create((short)128);
        var round = Vector256.Create((short)32);
        var cy = Vector256.Create((short)74);
        var cub = Vector256.Create((short)135);
        var cug = Vector256.Create((short)14);
        var cvg = Vector256.Create((short)34);
        var cvr = Vector256.Create((short)115);
        var alpha = Vector256.Create((byte)255);
        // UV çiftlerini iki katına çıkar: [u0 v0 u1 v1 ...] → U: u0 u0 u1 u1 ..., V: v0 v0 v1 v1 ...
        var dupU = Vector128.Create((byte)0, 0xFF, 0, 0xFF, 2, 0xFF, 2, 0xFF, 4, 0xFF, 4, 0xFF, 6, 0xFF, 6, 0xFF);
        var dupV = Vector128.Create((byte)1, 0xFF, 1, 0xFF, 3, 0xFF, 3, 0xFF, 5, 0xFF, 5, 0xFF, 7, 0xFF, 7, 0xFF);
        var dupU2 = Vector128.Create((byte)8, 0xFF, 8, 0xFF, 10, 0xFF, 10, 0xFF, 12, 0xFF, 12, 0xFF, 14, 0xFF, 14, 0xFF);
        var dupV2 = Vector128.Create((byte)9, 0xFF, 9, 0xFF, 11, 0xFF, 11, 0xFF, 13, 0xFF, 13, 0xFF, 15, 0xFF, 15, 0xFF);

        var x = 0;
        for (; x < width; x += 16)
        {
            var uv = Sse2.LoadVector128(srcUv + x);
            var u = Vector256.Create(Ssse3.Shuffle(uv, dupU), Ssse3.Shuffle(uv, dupU2)).AsInt16();
            var v = Vector256.Create(Ssse3.Shuffle(uv, dupV), Ssse3.Shuffle(uv, dupV2)).AsInt16();
            u = Avx2.Subtract(u, c128);
            v = Avx2.Subtract(v, c128);
            var yy = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(srcY + x));
            yy = Avx2.AddSaturate(Avx2.MultiplyLow(Avx2.Subtract(yy, y16), cy), round);

            var b = Avx2.ShiftRightArithmetic(Avx2.AddSaturate(yy, Avx2.MultiplyLow(u, cub)), 6);
            var g = Avx2.ShiftRightArithmetic(Avx2.SubtractSaturate(Avx2.SubtractSaturate(yy, Avx2.MultiplyLow(u, cug)), Avx2.MultiplyLow(v, cvg)), 6);
            var r = Avx2.ShiftRightArithmetic(Avx2.AddSaturate(yy, Avx2.MultiplyLow(v, cvr)), 6);

            var b8 = Avx2.PackUnsignedSaturate(b, b);
            var g8 = Avx2.PackUnsignedSaturate(g, g);
            var r8 = Avx2.PackUnsignedSaturate(r, r);
            var bg = Avx2.UnpackLow(b8, g8).AsInt16();
            var ra = Avx2.UnpackLow(r8, alpha).AsInt16();
            var lo = Avx2.UnpackLow(bg, ra).AsByte();
            var hi = Avx2.UnpackHigh(bg, ra).AsByte();
            Avx.Store(dst + x * 4, Avx2.Permute2x128(lo, hi, 0x20));
            Avx.Store(dst + x * 4 + 32, Avx2.Permute2x128(lo, hi, 0x31));
        }
        return x;
    }

    // ------------------------------------------------------------------ 2:1 küçültme

    /// <summary>BGRA kareyi her yönde yarıya indirir (2x2 ortalama).</summary>
    public static void HalveBgra(byte* src, int srcStride, int dstWidth, int dstHeight, byte* dst, int dstStride)
    {
        var evens = Vector256.Create(0, 2, 4, 6, 0, 2, 4, 6);
        var odds = Vector256.Create(1, 3, 5, 7, 1, 3, 5, 7);
        ForRows(dstHeight, 1, (start, end) =>
        {
            for (var row = start; row < end; row++)
            {
                var s0 = src + row * 2 * srcStride;
                var s1 = s0 + srcStride;
                var d = dst + row * dstStride;
                var x = 0;
                if (Avx2.IsSupported)
                {
                    for (; x + 4 <= dstWidth; x += 4)
                    {
                        var avg = Avx2.Average(Avx.LoadVector256(s0 + x * 8), Avx.LoadVector256(s1 + x * 8));
                        var e = Avx2.PermuteVar8x32(avg.AsInt32(), evens).AsByte();
                        var o = Avx2.PermuteVar8x32(avg.AsInt32(), odds).AsByte();
                        Sse2.Store(d + x * 4, Avx2.Average(e, o).GetLower());
                    }
                }
                for (; x < dstWidth; x++)
                {
                    for (var c = 0; c < 4; c++)
                        d[x * 4 + c] = (byte)((s0[x * 8 + c] + s0[x * 8 + 4 + c] + s1[x * 8 + c] + s1[x * 8 + 4 + c] + 2) >> 2);
                }
            }
        });
    }
}
