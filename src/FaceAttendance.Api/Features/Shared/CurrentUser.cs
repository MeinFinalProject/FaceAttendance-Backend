using System.Security.Claims;

namespace FaceAttendance.Api.Features.Shared;

// Data pengguna yang sedang login dibaca dari cookie sesi (lihat Features/Auth). Cookie itu
// ditandatangani server, jadi isinya tidak bisa diubah browser.
public static class CurrentUser
{
    public static int Id(this ClaimsPrincipal user) => int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
