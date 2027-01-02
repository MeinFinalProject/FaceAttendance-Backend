using System.Security.Claims;
using FaceAttendance.Api.Features.Attendance;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FaceAttendance.Api.Features.Sessions;

// Pindah ruang/jam sebuah sesi. Permanent = true: jadwal mingguannya ikut diubah (berlaku untuk
// minggu-minggu berikutnya juga); false = insidental, hanya pertemuan ini.
public sealed record MoveSession(string? RoomCode, string? Start, string? End, int EarlyMinutes, int LateMinutes, bool Permanent);

// Sesi tambahan (kuliah pengganti) untuk satu tanggal.
public sealed record ExtraSession(string? Date, string? Start, string? End, string? RoomCode, int EarlyMinutes, int LateMinutes);

public sealed record SessionDto(
    int Id, int ClassId, string CourseCode, string CourseName, string Group, string RoomCode, string Kind,
    DateOnly Date, DateTimeOffset StartsAt, DateTimeOffset EndsAt, int EarlyMinutes, int LateMinutes);

public static class SessionEndpoints
{
    // GET /api/rooms: daftar ruang untuk pilihan di form. Dipasang di grup /api/rooms (semua pengguna yang login).
    public static void MapRooms(this RouteGroupBuilder rooms) =>
        rooms.MapGet("/", async (AppDb db) =>
            await db.Rooms.OrderBy(r => r.Code).Select(r => new { r.Code, r.Name }).ToListAsync());

    // Dipasang di grup /api/lecturer.
    public static void MapLecturerSessions(this RouteGroupBuilder lecturer)
    {
        // Kelas yang saya ampu semester ini beserta jadwal mingguannya.
        lecturer.MapGet("/classes", async (ClaimsPrincipal user, AppDb db, Campus campus) =>
        {
            var me = user.Id();
            var classes = await db.Classes.Where(c => c.LecturerId == me && c.Term == campus.Term)
                .OrderBy(c => c.CourseCode).ThenBy(c => c.Group).ToListAsync();
            var ids = classes.Select(c => c.Id).ToList();
            var schedules = await db.Schedules.Include(s => s.Room).Where(s => ids.Contains(s.ClassId)).ToListAsync();
            var students = await db.KrsItems.Where(i => ids.Contains(i.ClassId) && i.Plan!.Status == KrsStatus.Approved)
                .GroupBy(i => i.ClassId).Select(g => new { ClassId = g.Key, Count = g.Count() }).ToListAsync();
            return classes.Select(c => new
            {
                c.Id,
                c.CourseCode,
                c.CourseName,
                c.Group,
                StudentCount = students.FirstOrDefault(s => s.ClassId == c.Id)?.Count ?? 0,
                Schedules = schedules.Where(s => s.ClassId == c.Id).Select(s => new
                {
                    s.Id,
                    Day = s.Day == DayOfWeek.Sunday ? 7 : (int)s.Day,
                    Start = s.Start.ToString("HH:mm"),
                    End = s.End.ToString("HH:mm"),
                    RoomCode = s.Room!.Code,
                    s.EarlyMinutes,
                    s.LateMinutes,
                }),
            });
        });

        // Sesi saya pada satu tanggal (default hari ini).
        lecturer.MapGet("/sessions", async (string? date, ClaimsPrincipal user, AppDb db, Campus campus, SessionService sessions) =>
        {
            var day = campus.Today;
            if (date is not null && !DateOnly.TryParseExact(date, "yyyy-MM-dd", out day))
            {
                return ApiErrors.BadRequest("invalid_date");
            }
            await sessions.EnsureForDateAsync(day);
            var me = user.Id();
            return Results.Ok(await db.Sessions.Where(s => s.Class!.LecturerId == me && s.LocalDate == day)
                .OrderBy(s => s.StartsAt).Select(ToDto).ToListAsync());
        });

        lecturer.MapPatch("/sessions/{id:int}", async (int id, MoveSession body, HttpContext http, ClaimsPrincipal user, AppDb db,
                                                         Campus campus, AttendanceService attendance) =>
        {
            var me = user.Id();
            var session = await db.Sessions.Include(s => s.Class).SingleOrDefaultAsync(s => s.Id == id && s.Class!.LecturerId == me);
            if (session is null)
            {
                return ApiErrors.NotFound();
            }
            var room = await db.Rooms.SingleOrDefaultAsync(r => r.Code == body.RoomCode);
            if (room is null || !TryTimes(body.Start, body.End, out var start, out var end) ||
                body.EarlyMinutes is < 0 or > 120 || body.LateMinutes < 0)
            {
                return ApiErrors.BadRequest("invalid_session");
            }

            Apply(session, session.LocalDate, start, end, room.Id, body.EarlyMinutes, body.LateMinutes, campus.Zone);
            if (session.Kind == SessionKinds.Regular && !body.Permanent)
            {
                session.Kind = SessionKinds.Moved;
            }
            if (body.Permanent && session.ScheduleId is int scheduleId)
            {
                // Ubah jadwal mingguan, lalu sesi-sesinya yang SUDAH dibuat tetapi belum mulai.
                var schedule = await db.Schedules.SingleAsync(s => s.Id == scheduleId);
                schedule.RoomId = room.Id;
                schedule.Start = start;
                schedule.End = end;
                schedule.EarlyMinutes = body.EarlyMinutes;
                schedule.LateMinutes = body.LateMinutes;
                var now = DateTimeOffset.UtcNow;
                var future = await db.Sessions.Where(s => s.ScheduleId == scheduleId && s.Id != id && s.StartsAt > now).ToListAsync();
                foreach (var s in future)
                {
                    Apply(s, s.LocalDate, start, end, room.Id, body.EarlyMinutes, body.LateMinutes, campus.Zone);
                }
            }
            if (!await SaveAndRebuildAsync(db, attendance, session)) // catatan yang sudah masuk diputuskan lagi
            {
                return Retry(http);
            }
            return Results.Ok(await db.Sessions.Where(s => s.Id == id).Select(ToDto).SingleAsync());
        });

        lecturer.MapPost("/classes/{classId:int}/sessions", async (int classId, ExtraSession body, HttpContext http, ClaimsPrincipal user,
                                                                   AppDb db, Campus campus, AttendanceService attendance) =>
        {
            var me = user.Id();
            if (!await db.Classes.AnyAsync(c => c.Id == classId && c.LecturerId == me))
            {
                return ApiErrors.NotFound();
            }
            var room = await db.Rooms.SingleOrDefaultAsync(r => r.Code == body.RoomCode);
            if (room is null || !DateOnly.TryParseExact(body.Date, "yyyy-MM-dd", out var date) ||
                !TryTimes(body.Start, body.End, out var start, out var end) || body.EarlyMinutes is < 0 or > 120 || body.LateMinutes < 0)
            {
                return ApiErrors.BadRequest("invalid_session");
            }
            var session = new Session { ClassId = classId, Kind = SessionKinds.Extra };
            Apply(session, date, start, end, room.Id, body.EarlyMinutes, body.LateMinutes, campus.Zone);
            db.Sessions.Add(session);
            if (!await SaveAndRebuildAsync(db, attendance, session)) // bila dibuat belakangan, catatan yang ada ikut dihitung
            {
                return Retry(http);
            }
            return Results.Json(
                await db.Sessions.Where(s => s.Id == session.Id).Select(ToDto).SingleAsync(),
                statusCode: StatusCodes.Status201Created);
        });
    }

    // Simpan perubahan sesi dan hitung ulang keputusannya dalam satu transaksi: kuliah tidak pernah tercatat di
    // ruang baru dengan daftar hadir dari ruang lama. Hasil false = Edge menyimpan keputusan untuk sesi ini pada
    // saat yang sama; semuanya dibatalkan dan dosen diminta mengulang.
    private static async Task<bool> SaveAndRebuildAsync(AppDb db, AttendanceService attendance, Session session)
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.SaveChangesAsync();
            await attendance.RebuildAsync(session.Id);
            await transaction.CommitAsync();
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    private static IResult Retry(HttpContext http)
    {
        http.Response.Headers.RetryAfter = "1";
        return ApiErrors.Error("retry", StatusCodes.Status503ServiceUnavailable);
    }

    private static readonly System.Linq.Expressions.Expression<Func<Session, SessionDto>> ToDto = s => new SessionDto(
        s.Id, s.ClassId, s.Class!.CourseCode, s.Class.CourseName, s.Class.Group, s.Room!.Code, s.Kind,
        s.LocalDate, s.StartsAt, s.EndsAt, s.EarlyMinutes, s.LateMinutes);

    private static bool TryTimes(string? startText, string? endText, out TimeOnly start, out TimeOnly end)
    {
        end = default;
        return TimeOnly.TryParseExact(startText, "HH:mm", out start) && TimeOnly.TryParseExact(endText, "HH:mm", out end) && end > start;
    }

    private static void Apply(Session s, DateOnly date, TimeOnly start, TimeOnly end, int roomId, int early, int late, TimeZoneInfo zone)
    {
        s.LocalDate = date;
        s.RoomId = roomId;
        s.StartsAt = AttendanceRules.ToUtc(date, start, zone);
        s.EndsAt = AttendanceRules.ToUtc(date, end, zone);
        s.EarlyMinutes = early;
        s.LateMinutes = late;
    }
}
