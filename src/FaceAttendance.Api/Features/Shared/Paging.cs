using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace FaceAttendance.Api.Features.Shared;

// Satu halaman hasil. NextCursor null = tidak ada halaman berikutnya 
// (properti null tidak ditulis ke JSON).
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);

// Kursor = posisi baris terakhir di halaman sebelumnya: kunci urutan (waktu) + Id sebagai pemecah seri.
// Dikirim ke klien sebagai teks base64url "buram": klien cukup mengembalikannya apa adanya, tidak perlu
// (dan tidak boleh bergantung pada) tahu isinya. Server bebas mengubah isinya kelak.
public readonly record struct Cursor(DateTimeOffset At, long Id)
{
    public string Encode() => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(
        string.Create(CultureInfo.InvariantCulture, $"{At.UtcTicks}.{Id}")));

    // Kosong = halaman pertama (berhasil, cursor null). Teks yang tidak bisa dibaca = gagal (jawab 400).
    public static bool TryParse(string? text, out Cursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }
        try
        {
            var parts = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(text)).Split('.');
            if (parts.Length == 2 &&
                long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
                long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                ticks <= DateTimeOffset.MaxValue.UtcTicks)
            {
                cursor = new Cursor(new DateTimeOffset(ticks, TimeSpan.Zero), id);
                return true;
            }
        }
        catch (FormatException)
        {
            // bukan base64url
        }
        return false;
    }
}

public static class Paging
{
    public const int DefaultSize = 20;
    public const int MaxSize = 100;

    public static int Size(int? limit) => Math.Clamp(limit ?? DefaultSize, 1, MaxSize);

    // rows diambil size + 1 baris. Kalau baris ke-(size+1) ada, berarti masih ada halaman berikutnya,
    // dan kursornya = posisi baris terakhir yang DITAMPILKAN (baris ke-size).
    public static Page<T> ToPage<T>(List<T> rows, int size, Func<T, Cursor> positionOf) =>
        rows.Count > size
            ? new Page<T>(rows.GetRange(0, size), positionOf(rows[size - 1]).Encode())
            : new Page<T>(rows, null);
}
