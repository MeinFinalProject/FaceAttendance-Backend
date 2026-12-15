using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendance.Api.Features.Devices;

// Token perangkat = "kartu akses" Edge. Alurnya:
//   1. Admin mendaftarkan perangkat -> server membuat 32 byte acak -> token (43 huruf base64url).
//   2. Token diperlihatkan SEKALI ke admin, lalu ditulis ke data/device.json di Edge.
//   3. Server hanya menyimpan SHA-256 token. Kalau database bocor, token aslinya tetap tidak diketahui.
//   4. Setiap permintaan Edge membawa "Authorization: Bearer <token>"; server meng-hash token itu
//      dan mencari perangkat dengan hash yang sama.
public static class DeviceAuth
{
    private const string ItemKey = "device";

    public static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    // null = tidak ada token, token salah, atau perangkat sudah dicabut.
    public static async Task<Device?> AuthenticateAsync(HttpContext http, AppDb db)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return null;
        }
        var hash = HashToken(header["Bearer ".Length..].Trim());
        return await db.Devices.SingleOrDefaultAsync(d => d.TokenHash == hash && d.RevokedAt == null);
    }

    // Perangkat yang sudah diautentikasi DeviceAuthFilter untuk request ini.
    public static Device Current(HttpContext http) => (Device)http.Items[ItemKey]!;

    internal static void SetCurrent(HttpContext http, Device device) => http.Items[ItemKey] = device;
}

// Endpoint filter = kode yang berjalan SEBELUM handler endpoint (mirip middleware, tetapi hanya untuk
// endpoint dalam grupnya). Dipasang di grup /api/device: semua endpoint perangkat otomatis terlindungi.
public sealed class DeviceAuthFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var db = http.RequestServices.GetRequiredService<AppDb>();
        var device = await DeviceAuth.AuthenticateAsync(http, db);
        if (device is null)
        {
            return ApiErrors.Error("unauthorized", StatusCodes.Status401Unauthorized);
        }
        DeviceAuth.SetCurrent(http, device);
        return await next(context);
    }
}
