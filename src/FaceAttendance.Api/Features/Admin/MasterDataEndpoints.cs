using FaceAttendance.Api.Features.Auth;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendance.Api.Features.Admin;

public sealed record CreateUser(string? Username, string? Name, string? Role, string? Password, string? AdvisorUsername);

public sealed record ResetPassword(string? Password);

public sealed record CreateRoom(string? Code, string? Name);

public sealed record CreateClass(string? Term, string? CourseCode, string? CourseName, string? Group, string? LecturerUsername);

// Hari memakai nomor ISO: 1 = Senin ... 7 = Minggu. Jam "HH:mm" jam dinding kampus.
public sealed record CreateSchedule(int ClassId, int Day, string? Start, string? End, string? RoomCode, int EarlyMinutes, int LateMinutes);

public sealed record SetKrs(string? Username, List<int>? ClassIds);

// Data induk: pengguna, ruang, kelas, jadwal. Diisi lewat skrip seed (scripts/seed-dev.ps1), bukan
// lewat portal; portal hanya membaca dan memakainya.
//
// Jalur setiap endpoint ditulis SEKALI: awalan /api/admin di MapGroup (Program.cs), sisanya di MapPost/MapGet.
// Jawaban "dibuat" = 201 + JSON tanpa header Location, karena tidak ada GET per item yang bisa ditunjuk.
public static class MasterDataEndpoints
{
    public static void MapMasterData(this RouteGroupBuilder admin)
    {
        admin.MapPost("/users", async (CreateUser body, AppDb db) =>
        {
            var username = body.Username?.Trim() ?? "";
            var name = body.Name?.Trim() ?? "";
            if (username.Length == 0 || name.Length == 0 || body.Role is not (Roles.Student or Roles.Lecturer) ||
                (body.Role == Roles.Student && !Nrp.IsValid(username)) || (body.Password ?? "").Length < AuthEndpoints.MinPasswordLength)
            {
                return ApiErrors.BadRequest("invalid_user");
            }
            if (await db.Users.AnyAsync(u => u.Username == username))
            {
                return ApiErrors.Conflict("username_exists");
            }
            int? advisorId = null;
            if (!string.IsNullOrEmpty(body.AdvisorUsername))
            {
                advisorId = await db.Users.Where(u => u.Username == body.AdvisorUsername && u.Role == Roles.Lecturer)
                    .Select(u => (int?)u.Id).SingleOrDefaultAsync();
                if (advisorId is null)
                {
                    return ApiErrors.BadRequest("unknown_advisor");
                }
            }
            var user = new User { Username = username, Name = name, Role = body.Role, PasswordHash = "", AdvisorId = advisorId };
            user.PasswordHash = AuthEndpoints.HashPassword(user, body.Password!);
            db.Users.Add(user);
            await db.SaveChangesAsync();
            return Results.Json(new { user.Id, user.Username, user.Name, user.Role }, statusCode: StatusCodes.Status201Created);
        });

        admin.MapGet("/users", async (string? role, AppDb db) =>
            await db.Users.Where(u => role == null || u.Role == role).OrderBy(u => u.Username)
                .Select(u => new { u.Id, u.Username, u.Name, u.Role, AdvisorUsername = u.Advisor!.Username })
                .ToListAsync());

        admin.MapPut("/users/{username}/password", async (string username, ResetPassword body, AppDb db) =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.Username == username);
            if (user is null)
            {
                return ApiErrors.NotFound();
            }
            if ((body.Password ?? "").Length < AuthEndpoints.MinPasswordLength)
            {
                return ApiErrors.BadRequest("weak_password");
            }
            user.PasswordHash = AuthEndpoints.HashPassword(user, body.Password!);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        admin.MapPost("/rooms", async (CreateRoom body, AppDb db) =>
        {
            var code = body.Code?.Trim() ?? "";
            if (code.Length == 0)
            {
                return ApiErrors.BadRequest("invalid_room");
            }
            if (await db.Rooms.AnyAsync(r => r.Code == code))
            {
                return ApiErrors.Conflict("room_exists");
            }
            var room = new Room { Code = code, Name = body.Name?.Trim() ?? code };
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            return Results.Json(new { room.Id, room.Code, room.Name }, statusCode: StatusCodes.Status201Created);
        });

        admin.MapPost("/classes", async (CreateClass body, AppDb db) =>
        {
            var lecturerId = await db.Users.Where(u => u.Username == body.LecturerUsername && u.Role == Roles.Lecturer)
                .Select(u => (int?)u.Id).SingleOrDefaultAsync();
            if (lecturerId is null || string.IsNullOrWhiteSpace(body.Term) || string.IsNullOrWhiteSpace(body.CourseCode) ||
                string.IsNullOrWhiteSpace(body.CourseName) || string.IsNullOrWhiteSpace(body.Group))
            {
                return ApiErrors.BadRequest("invalid_class");
            }
            var item = new Class
            {
                Term = body.Term.Trim(),
                CourseCode = body.CourseCode.Trim(),
                CourseName = body.CourseName.Trim(),
                Group = body.Group.Trim(),
                LecturerId = lecturerId.Value,
            };
            db.Classes.Add(item);
            await db.SaveChangesAsync();
            return Results.Json(new { item.Id, item.CourseCode, item.Group }, statusCode: StatusCodes.Status201Created);
        });

        admin.MapGet("/classes", async (AppDb db) =>
            await db.Classes.OrderBy(c => c.Id)
                .Select(c => new { c.Id, c.Term, c.CourseCode, c.CourseName, c.Group, LecturerUsername = c.Lecturer!.Username })
                .ToListAsync());

        admin.MapPost("/schedules", async (CreateSchedule body, AppDb db) =>
        {
            var room = await db.Rooms.SingleOrDefaultAsync(r => r.Code == body.RoomCode);
            if (room is null || !await db.Classes.AnyAsync(c => c.Id == body.ClassId) || body.Day is < 1 or > 7 ||
                !TimeOnly.TryParseExact(body.Start, "HH:mm", out var start) || !TimeOnly.TryParseExact(body.End, "HH:mm", out var end) ||
                end <= start || body.EarlyMinutes is < 0 or > 120 || body.LateMinutes < 0)
            {
                return ApiErrors.BadRequest("invalid_schedule");
            }
            var schedule = new Schedule
            {
                ClassId = body.ClassId,
                Day = (DayOfWeek)(body.Day % 7), // ISO 7 (Minggu) -> DayOfWeek.Sunday (0)
                Start = start,
                End = end,
                RoomId = room.Id,
                EarlyMinutes = body.EarlyMinutes,
                LateMinutes = body.LateMinutes,
            };
            db.Schedules.Add(schedule);
            await db.SaveChangesAsync();
            return Results.Json(new { schedule.Id }, statusCode: StatusCodes.Status201Created);
        });

        // Untuk seed dan uji: tetapkan KRS semester berjalan seorang mahasiswa langsung "approved".
        admin.MapPost("/krs", async (SetKrs body, AppDb db, Campus campus) =>
        {
            var student = await db.Users.SingleOrDefaultAsync(u => u.Username == body.Username && u.Role == Roles.Student);
            var ids = body.ClassIds ?? [];
            if (student is null || ids.Count == 0 ||
                await db.Classes.CountAsync(c => ids.Contains(c.Id) && c.Term == campus.Term) != ids.Distinct().Count())
            {
                return ApiErrors.BadRequest("invalid_krs");
            }
            var plan = await db.KrsPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.StudentId == student.Id && p.Term == campus.Term);
            if (plan is null)
            {
                plan = new KrsPlan { StudentId = student.Id, Term = campus.Term, Status = KrsStatus.Approved };
                db.KrsPlans.Add(plan);
            }
            plan.Items = ids.Distinct().Select(id => new KrsItem { ClassId = id }).ToList();
            plan.Status = KrsStatus.Approved;
            plan.Note = null;
            plan.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }
}
