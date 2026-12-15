using System.Security.Claims;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendance.Api.Features.Auth;

public sealed record LoginRequest(string? Username, string? Password);

public sealed record ChangePassword(string? Current, string? New);

public sealed record Me(int Id, string Username, string Name, string Role, bool IsAdvisor);

// Login portal dengan cookie sesi:
//   1. Browser mengirim username + password.
//   2. Server mencocokkan password dengan hash-nya (PasswordHasher: PBKDF2 + salt, ribuan putaran).
//   3. Cocok -> server membuat cookie terenkripsi berisi id, nama, dan peran; browser menyimpannya
//      (HttpOnly: JavaScript tidak bisa membacanya) dan mengirimnya otomatis di setiap request.
//   4. Endpoint yang butuh peran tertentu cukup memeriksa isi cookie itu, tanpa ke database.
public static class AuthEndpoints
{
    public const string LoginLimit = "login";
    public const int MinPasswordLength = 8;
    private static readonly PasswordHasher<User> Hasher = new();

    public static string HashPassword(User user, string password) => Hasher.HashPassword(user, password);

    public static void MapAuth(this RouteGroupBuilder auth)
    {
        auth.MapPost("/login", async (LoginRequest body, HttpContext http, AppDb db) =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.Username == (body.Username ?? "").Trim());
            if (user is null || string.IsNullOrEmpty(body.Password) ||
                Hasher.VerifyHashedPassword(user, user.PasswordHash, body.Password) == PasswordVerificationResult.Failed)
            {
                // Satu pesan untuk "user tidak ada" dan "password salah": penebak tidak tahu mana yang benar.
                return ApiErrors.Error("invalid_credentials", StatusCodes.Status401Unauthorized);
            }
            var identity = new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                    new Claim(ClaimTypes.Name, user.Username),
                    new Claim(ClaimTypes.Role, user.Role),
                ],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            return Results.Ok(await MeAsync(db, user.Id));
        }).RequireRateLimiting(LoginLimit);

        auth.MapPost("/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });

        auth.MapGet("/me", async (ClaimsPrincipal user, AppDb db) => Results.Ok(await MeAsync(db, user.Id())))
            .RequireAuthorization();

        auth.MapPost("/password", async (ChangePassword body, ClaimsPrincipal principal, AppDb db) =>
        {
            var user = await db.Users.SingleAsync(u => u.Id == principal.Id());
            if (string.IsNullOrEmpty(body.Current) ||
                Hasher.VerifyHashedPassword(user, user.PasswordHash, body.Current) == PasswordVerificationResult.Failed)
            {
                return ApiErrors.BadRequest("wrong_password");
            }
            if ((body.New ?? "").Length < MinPasswordLength)
            {
                return ApiErrors.BadRequest("weak_password");
            }
            user.PasswordHash = HashPassword(user, body.New!);
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization();
    }

    // IsAdvisor: dosen yang punya mahasiswa wali -> frontend menampilkan menu dosen wali.
    private static async Task<Me> MeAsync(AppDb db, int id)
    {
        var user = await db.Users.SingleAsync(u => u.Id == id);
        var isAdvisor = user.Role == Roles.Lecturer && await db.Users.AnyAsync(u => u.AdvisorId == id);
        return new Me(user.Id, user.Username, user.Name, user.Role, isAdvisor);
    }
}
