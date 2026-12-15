namespace FaceAttendance.Api.Features.Shared;

// Bentuk data "di kabel": embedding dan gambar dikirim sebagai base64.
public static class Wire
{
    // false bila teks kosong atau bukan base64 yang sah. Awalan "data:image/jpeg;base64," dari
    // canvas.toDataURL() di browser ikut dibuang.
    public static bool TryDecodeBase64(string? text, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        var comma = text.StartsWith("data:", StringComparison.Ordinal) ? text.IndexOf(',') : -1;
        try
        {
            bytes = Convert.FromBase64String(comma >= 0 ? text[(comma + 1)..] : text);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
