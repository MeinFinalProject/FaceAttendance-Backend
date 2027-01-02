using System.Runtime.InteropServices;
using SkiaSharp;

namespace FaceAttendance.Infrastructure.Face;

// Gambar RGB 8-bit di memori: Pixels = R,G,B,R,G,B,... baris demi baris.
public sealed record RgbImage(int Width, int Height, byte[] Pixels)
{
    public const int MaxSide = 4096;

    // JPEG/PNG dari browser -> RgbImage. null = bukan gambar yang bisa dibaca atau terlalu besar.
    public static RgbImage? Decode(byte[] encoded)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(encoded));
        if (codec is null || codec.Info.Width is <= 0 or > MaxSide || codec.Info.Height is <= 0 or > MaxSide)
        {
            return null;
        }
        // Minta Skia langsung menulis RGBA (urutan byte tetap, tidak bergantung sistem operasi).
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = SKBitmap.Decode(codec, info);
        if (bitmap is null)
        {
            return null;
        }
        var rgba = bitmap.Bytes;
        var rgb = new byte[info.Width * info.Height * 3];
        for (int y = 0; y < info.Height; y++)
        {
            for (int x = 0; x < info.Width; x++)
            {
                var from = y * bitmap.RowBytes + x * 4;
                var to = (y * info.Width + x) * 3;
                rgb[to] = rgba[from];
                rgb[to + 1] = rgba[from + 1];
                rgb[to + 2] = rgba[from + 2];
            }
        }
        return new RgbImage(info.Width, info.Height, rgb);
    }

    public byte[] EncodePng()
    {
        var rgba = new byte[Width * Height * 4];
        for (int i = 0; i < Width * Height; i++)
        {
            rgba[i * 4] = Pixels[i * 3];
            rgba[i * 4 + 1] = Pixels[i * 3 + 1];
            rgba[i * 4 + 2] = Pixels[i * 3 + 2];
            rgba[i * 4 + 3] = 255;
        }
        using var bitmap = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    // Rata-rata kecerahan (luma 0-255) di dalam kotak [x1, y1, x2, y2].
    public double Brightness(float[] box)
    {
        int x1 = Math.Clamp((int)box[0], 0, Width - 1), y1 = Math.Clamp((int)box[1], 0, Height - 1);
        int x2 = Math.Clamp((int)box[2], x1 + 1, Width), y2 = Math.Clamp((int)box[3], y1 + 1, Height);
        double sum = 0;
        for (int y = y1; y < y2; y++)
        {
            for (int x = x1; x < x2; x++)
            {
                var i = (y * Width + x) * 3;
                sum += 0.299 * Pixels[i] + 0.587 * Pixels[i + 1] + 0.114 * Pixels[i + 2];
            }
        }
        return sum / ((x2 - x1) * (y2 - y1));
    }
}

// Warp yang SAMA PERSIS dengan shader Edge (warp_tensorize.hlsl): untuk tiap piksel keluaran,
// cari titik asalnya lewat matriks dstToSrc, ambil warnanya secara bilinear, lalu normalisasi.
// Kesamaan inilah yang membuat embedding dari web cocok dengan embedding dari Edge (rata-rata
// kemiripan 0,994 pada 50 foto uji).
public static class Warp
{
    // dstToSrc = [a, b, c, d, e, f]: srcX = a*x + b*y + c, srcY = d*x + e*y + f (koordinat kontinu).
    // fill = true: titik di luar gambar diisi nilai "hitam ternormalisasi" (bias); false: ambil tepi terdekat.
    // Hasil: tensor CHW float (plane R, plane G, plane B), nilai = rgb * scale + bias.
    public static float[] ToTensor(RgbImage image, double[] dstToSrc, int width, int height, bool fill, float scale, float bias)
    {
        var plane = width * height;
        var tensor = new float[plane * 3];
        int w = image.Width, h = image.Height;
        var px = image.Pixels;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                // Pusat piksel keluaran = (x + 0,5, y + 0,5).
                double dx = x + 0.5, dy = y + 0.5;
                double sx = dstToSrc[0] * dx + dstToSrc[1] * dy + dstToSrc[2];
                double sy = dstToSrc[3] * dx + dstToSrc[4] * dy + dstToSrc[5];
                var outside = sx < 0 || sx >= w || sy < 0 || sy >= h;
                var o = y * width + x;
                if (fill && outside)
                {
                    tensor[o] = tensor[plane + o] = tensor[2 * plane + o] = bias;
                    continue;
                }
                sx = Math.Clamp(sx, 0, w - 1);
                sy = Math.Clamp(sy, 0, h - 1);
                // Koordinat kontinu -> indeks piksel: kurangi 0,5 lalu interpolasi empat tetangga.
                double fx = sx - 0.5, fy = sy - 0.5;
                double x0 = Math.Floor(fx), y0 = Math.Floor(fy);
                double ax = fx - x0, ay = fy - y0;
                int xa = Math.Clamp((int)x0, 0, w - 1), xb = Math.Clamp((int)x0 + 1, 0, w - 1);
                int ya = Math.Clamp((int)y0, 0, h - 1), yb = Math.Clamp((int)y0 + 1, 0, h - 1);
                double w00 = (1 - ax) * (1 - ay), w10 = ax * (1 - ay), w01 = (1 - ax) * ay, w11 = ax * ay;
                int p00 = (ya * w + xa) * 3, p10 = (ya * w + xb) * 3, p01 = (yb * w + xa) * 3, p11 = (yb * w + xb) * 3;
                for (int c = 0; c < 3; c++)
                {
                    var v = px[p00 + c] * w00 + px[p10 + c] * w10 + px[p01 + c] * w01 + px[p11 + c] * w11;
                    tensor[c * plane + o] = (float)(v * scale + bias);
                }
            }
        }
        return tensor;
    }

    // Tensor CHW -> gambar RGB (kebalikan normalisasi), untuk crop wajah yang ditampilkan ke dosen wali.
    public static RgbImage ToImage(float[] tensor, int width, int height, float scale, float bias)
    {
        var plane = width * height;
        var pixels = new byte[plane * 3];
        for (int i = 0; i < plane; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                pixels[i * 3 + c] = (byte)Math.Clamp(Math.Round((tensor[c * plane + i] - bias) / scale), 0, 255);
            }
        }
        return new RgbImage(width, height, pixels);
    }

    // Similarity transform (putar + skala seragam + geser) yang memetakan landmark ke template,
    // dicari dengan least squares; hasilnya dibalik menjadi dstToSrc untuk ToTensor.
    // Model [a -b tx; b a ty]: rumus tertutup dari titik-titik yang sudah dikurangi rata-ratanya.
    public static double[] AlignToTemplate(float[] landmarks, ReadOnlySpan<double> template)
    {
        var n = template.Length / 2;
        double mx = 0, my = 0, mu = 0, mv = 0;
        for (int i = 0; i < n; i++)
        {
            mx += landmarks[2 * i]; my += landmarks[2 * i + 1];
            mu += template[2 * i]; mv += template[2 * i + 1];
        }
        mx /= n; my /= n; mu /= n; mv /= n;
        double num_a = 0, num_b = 0, den = 0;
        for (int i = 0; i < n; i++)
        {
            double x = landmarks[2 * i] - mx, y = landmarks[2 * i + 1] - my;
            double u = template[2 * i] - mu, v = template[2 * i + 1] - mv;
            num_a += x * u + y * v;
            num_b += x * v - y * u;
            den += x * x + y * y;
        }
        double a = num_a / den, b = num_b / den;
        double tx = mu - a * mx + b * my, ty = mv - b * mx - a * my;

        // Balik [a -b; b a] -> [a b; -b a] / (a^2 + b^2), lalu geser balik.
        var det = a * a + b * b;
        double ia = a / det, ib = b / det;
        return [ia, ib, -(ia * tx + ib * ty), -ib, ia, -(-ib * tx + ia * ty)];
    }
}
