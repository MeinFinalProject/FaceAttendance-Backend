using System.Security.Cryptography;
using System.Text;
using FaceAttendance.Api.Features.Shared;
using Microsoft.Extensions.Options;

namespace FaceAttendance.Api.Features.Admin;

// Bagian "Admin" di appsettings.json. Kosong = semua permintaan admin ditolak.
public sealed class AdminOptions
{
    public const string Section = "Admin";

    public string ApiKey { get; set; } = "";
}

// Penjaga /api/admin: header X-Admin-Key harus sama dengan AdminOptions.ApiKey. Admin hanya
// dipakai untuk data induk dan skrip (seed, uji); dosen dan mahasiswa memakai login portal.
public sealed class AdminKeyFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var expected = http.RequestServices.GetRequiredService<IOptions<AdminOptions>>().Value.ApiKey;
        var given = http.Request.Headers["X-Admin-Key"].ToString();

        // FixedTimeEquals: lama perbandingan tidak bergantung pada berapa huruf yang cocok, jadi kunci
        // tidak bisa ditebak huruf demi huruf dengan mengukur waktu jawaban.
        if (string.IsNullOrEmpty(expected) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected)))
        {
            return ApiErrors.Error("unauthorized", StatusCodes.Status401Unauthorized);
        }
        return await next(context);
    }
}
