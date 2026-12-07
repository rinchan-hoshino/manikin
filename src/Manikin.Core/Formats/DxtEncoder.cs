namespace Manikin.Core.Formats;

/// <summary>
/// Pure C# BC1 (DXT1) and BC3 (DXT5) 4x4 block texture compressor for Source VTF encoding.
/// </summary>
public static class DxtEncoder
{
    public static byte[] EncodeDxt1(ReadOnlySpan<byte> rgba, int width, int height)
    {
        int bw = Math.Max(1, (width + 3) / 4);
        int bh = Math.Max(1, (height + 3) / 4);
        byte[] output = new byte[bw * bh * 8];
        Span<byte> block = stackalloc byte[64];
        int dst = 0;

        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                ExtractBlock(rgba, width, height, bx * 4, by * 4, block);
                CompressColorBlock(block, output.AsSpan(dst, 8));
                dst += 8;
            }
        }
        return output;
    }

    public static byte[] EncodeDxt5(ReadOnlySpan<byte> rgba, int width, int height)
    {
        int bw = Math.Max(1, (width + 3) / 4);
        int bh = Math.Max(1, (height + 3) / 4);
        byte[] output = new byte[bw * bh * 16];
        Span<byte> block = stackalloc byte[64];
        int dst = 0;

        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                ExtractBlock(rgba, width, height, bx * 4, by * 4, block);
                CompressAlphaBlock(block, output.AsSpan(dst, 8));
                CompressColorBlock(block, output.AsSpan(dst + 8, 8));
                dst += 16;
            }
        }
        return output;
    }

    private static void ExtractBlock(ReadOnlySpan<byte> rgba, int width, int height, int x0, int y0, Span<byte> block)
    {
        int p = 0;
        for (int dy = 0; dy < 4; dy++)
        {
            int sy = Math.Min(y0 + dy, height - 1);
            for (int dx = 0; dx < 4; dx++)
            {
                int sx = Math.Min(x0 + dx, width - 1);
                int src = (sy * width + sx) * 4;
                block[p++] = rgba[src];
                block[p++] = rgba[src + 1];
                block[p++] = rgba[src + 2];
                block[p++] = rgba[src + 3];
            }
        }
    }

    private static void CompressAlphaBlock(ReadOnlySpan<byte> block, Span<byte> dst)
    {
        byte minA = 255, maxA = 0;
        for (int i = 0; i < 16; i++)
        {
            byte a = block[i * 4 + 3];
            if (a < minA) minA = a;
            if (a > maxA) maxA = a;
        }

        dst[0] = maxA;
        dst[1] = minA;

        if (maxA == minA)
        {
            dst[2] = dst[3] = dst[4] = dst[5] = dst[6] = dst[7] = 0;
            return;
        }

        Span<int> palette = stackalloc int[8];
        palette[0] = maxA;
        palette[1] = minA;
        for (int k = 1; k <= 6; k++)
        {
            palette[k + 1] = ((7 - k) * maxA + k * minA + 3) / 7;
        }

        ulong bits = 0;
        for (int i = 0; i < 16; i++)
        {
            int a = block[i * 4 + 3];
            int bestIdx = 0;
            int bestErr = int.MaxValue;
            for (int k = 0; k < 8; k++)
            {
                int err = Math.Abs(a - palette[k]);
                if (err < bestErr)
                {
                    bestErr = err;
                    bestIdx = k;
                }
            }
            bits |= ((ulong)bestIdx) << (3 * i);
        }

        for (int i = 0; i < 6; i++)
            dst[2 + i] = (byte)((bits >> (8 * i)) & 0xFF);
    }

    private static void CompressColorBlock(ReadOnlySpan<byte> block, Span<byte> dst)
    {
        int minR = 255, minG = 255, minB = 255;
        int maxR = 0, maxG = 0, maxB = 0;
        float meanR = 0f, meanG = 0f, meanB = 0f;

        for (int i = 0; i < 16; i++)
        {
            int r = block[i * 4];
            int g = block[i * 4 + 1];
            int b = block[i * 4 + 2];
            if (r < minR) minR = r;
            if (g < minG) minG = g;
            if (b < minB) minB = b;
            if (r > maxR) maxR = r;
            if (g > maxG) maxG = g;
            if (b > maxB) maxB = b;
            meanR += r;
            meanG += g;
            meanB += b;
        }

        meanR *= 1f / 16f;
        meanG *= 1f / 16f;
        meanB *= 1f / 16f;

        int end0R = maxR, end0G = maxG, end0B = maxB;
        int end1R = minR, end1G = minG, end1B = minB;

        // Estimate the dominant color axis via covariance matrix power iteration instead of a fixed AABB inset.
        float vx = maxR - minR;
        float vy = maxG - minG;
        float vz = maxB - minB;
        float vLen = MathF.Sqrt(vx * vx + vy * vy + vz * vz);
        if (vLen > 1e-4f)
        {
            float covRR = 0f, covRG = 0f, covRB = 0f;
            float covGG = 0f, covGB = 0f, covBB = 0f;
            for (int i = 0; i < 16; i++)
            {
                float dr = block[i * 4] - meanR;
                float dg = block[i * 4 + 1] - meanG;
                float db = block[i * 4 + 2] - meanB;
                covRR += dr * dr;
                covRG += dr * dg;
                covRB += dr * db;
                covGG += dg * dg;
                covGB += dg * db;
                covBB += db * db;
            }

            vx /= vLen;
            vy /= vLen;
            vz /= vLen;
            for (int iter = 0; iter < 6; iter++)
            {
                float nx = covRR * vx + covRG * vy + covRB * vz;
                float ny = covRG * vx + covGG * vy + covGB * vz;
                float nz = covRB * vx + covGB * vy + covBB * vz;
                float nLen = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                if (nLen <= 1e-6f)
                    break;
                vx = nx / nLen;
                vy = ny / nLen;
                vz = nz / nLen;
            }

            float minProj = float.PositiveInfinity;
            float maxProj = float.NegativeInfinity;
            int minIdx = 0;
            int maxIdx = 0;
            for (int i = 0; i < 16; i++)
            {
                float proj = (block[i * 4] - meanR) * vx +
                             (block[i * 4 + 1] - meanG) * vy +
                             (block[i * 4 + 2] - meanB) * vz;
                if (proj < minProj)
                {
                    minProj = proj;
                    minIdx = i;
                }
                if (proj > maxProj)
                {
                    maxProj = proj;
                    maxIdx = i;
                }
            }

            end0R = block[maxIdx * 4];
            end0G = block[maxIdx * 4 + 1];
            end0B = block[maxIdx * 4 + 2];
            end1R = block[minIdx * 4];
            end1G = block[minIdx * 4 + 1];
            end1B = block[minIdx * 4 + 2];
        }

        ushort c0 = ToRgb565(end0R, end0G, end0B);
        ushort c1 = ToRgb565(end1R, end1G, end1B);

        // Enforce 4-color opaque mode (c0 > c1)
        if (c0 < c1)
        {
            (c0, c1) = (c1, c0);
        }

        dst[0] = (byte)(c0 & 0xFF);
        dst[1] = (byte)(c0 >> 8);
        dst[2] = (byte)(c1 & 0xFF);
        dst[3] = (byte)(c1 >> 8);

        if (c0 == c1)
        {
            dst[4] = dst[5] = dst[6] = dst[7] = 0;
            return;
        }

        Span<int> pr = stackalloc int[4];
        Span<int> pg = stackalloc int[4];
        Span<int> pb = stackalloc int[4];
        FromRgb565(c0, out pr[0], out pg[0], out pb[0]);
        FromRgb565(c1, out pr[1], out pg[1], out pb[1]);
        pr[2] = (2 * pr[0] + pr[1] + 1) / 3;
        pg[2] = (2 * pg[0] + pg[1] + 1) / 3;
        pb[2] = (2 * pb[0] + pb[1] + 1) / 3;
        pr[3] = (pr[0] + 2 * pr[1] + 1) / 3;
        pg[3] = (pg[0] + 2 * pg[1] + 1) / 3;
        pb[3] = (pb[0] + 2 * pb[1] + 1) / 3;

        uint indices = 0;
        for (int i = 0; i < 16; i++)
        {
            int r = block[i * 4];
            int g = block[i * 4 + 1];
            int b = block[i * 4 + 2];

            int bestIdx = 0;
            int bestDist = int.MaxValue;
            for (int k = 0; k < 4; k++)
            {
                int dr = r - pr[k];
                int dg = g - pg[k];
                int db = b - pb[k];
                int dist = dr * dr + dg * dg + db * db;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = k;
                }
            }
            indices |= ((uint)bestIdx) << (2 * i);
        }

        dst[4] = (byte)(indices & 0xFF);
        dst[5] = (byte)((indices >> 8) & 0xFF);
        dst[6] = (byte)((indices >> 16) & 0xFF);
        dst[7] = (byte)((indices >> 24) & 0xFF);
    }

    private static ushort ToRgb565(int r, int g, int b)
    {
        int r5 = (Math.Clamp(r, 0, 255) * 31 + 127) / 255;
        int g6 = (Math.Clamp(g, 0, 255) * 63 + 127) / 255;
        int b5 = (Math.Clamp(b, 0, 255) * 31 + 127) / 255;
        return (ushort)((r5 << 11) | (g6 << 5) | b5);
    }

    private static void FromRgb565(ushort c, out int r, out int g, out int b)
    {
        r = ((c >> 11) & 31); r = (r << 3) | (r >> 2);
        g = ((c >> 5) & 63); g = (g << 2) | (g >> 4);
        b = (c & 31); b = (b << 3) | (b >> 2);
    }
}
