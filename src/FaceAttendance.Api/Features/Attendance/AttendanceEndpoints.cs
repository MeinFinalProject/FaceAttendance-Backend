using System.Globalization;
using System.Security.Claims;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using FaceAttendance.Infrastructure.Realtime;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FaceAttendance.Api.Features.Attendance;

// Override dosen: present / late / absent = tetapkan manual; auto = cabut override, kembali ke Edge.
public sealed record OverrideRequest(string? Status);

public static class AttendanceEndpoints
{
    public const string Auto = "auto";

    // Dipasang di grup /api/lecturer.
    public static void MapLecturerAttendance(this RouteGroupBuilder lecturer)
    {
        // Daftar hadir satu sesi: semua mahasiswa yang KRS-nya disetujui untuk kelas itu.
        // Status null = belum terlihat (frontend menampilkan "tidak hadir" bila sesi sudah selesai).
        lecturer.MapGet("/sessions/{id:int}/roster", async (int id, ClaimsPrincipal user, AppDb db) =>
        {
            var me = user.Id();
            var session = await db.Sessions.Include(s => s.Class).Include(s => s.Room)
                .SingleOrDefaultAsync(s => s.Id == id && s.Class!.LecturerId == me);
            if (session is null)
            {
                return ApiErrors.NotFound();
            }
            var students = await StudentsOfClass(db, session.ClassId)
                .Select(u => new { u.Id, u.Username, u.Name }).ToListAsync();
            var records = await db.AttendanceRecords.Where(a => a.SessionId == id)
                .Select(a => new { a.StudentId, a.Status, a.IsManual, a.SeenAt, a.EventId, Similarity = (double?)a.Event!.Similarity, a.Version })
                .ToListAsync();
            return Results.Ok(new
            {
                Session = new
                {
                    session.Id,
                    session.Class!.CourseName,
                    session.Class.Group,
                    RoomCode = session.Room!.Code,
                    session.StartsAt,
                    session.EndsAt,
                    Ended = session.EndsAt < DateTimeOffset.UtcNow,
                },
                Students = students.OrderBy(s => s.Username).Select(s =>
                {
                    var r = records.FirstOrDefault(x => x.StudentId == s.Id);
                    return new
                    {
                        StudentId = s.Id,
                        Nrp = s.Username,
                        s.Name,
                        r?.Status,
                        IsManual = r?.IsManual ?? false,
                        r?.SeenAt,
                        r?.EventId,
                        r?.Similarity,
                        Etag = ETagOf(r?.Version ?? 0), // dikirim balik di If-Match saat override
                    };
                }),
            });
        });

        // Override dengan optimistic concurrency. Dosen mengirim header If-Match berisi etag baris yang ia
        // lihat di daftar hadir. Bila baris itu sudah berubah sejak dibaca (Edge baru mencatat mahasiswa itu,
        // atau dosen yang sama mengubahnya dari tab lain), server menolak dengan 412 alih-alih menimpa diam-diam.
        lecturer.MapPut("/sessions/{id:int}/attendance/{studentId:int}", async (int id, int studentId, OverrideRequest body,
            HttpContext http, ClaimsPrincipal user, AppDb db, AttendanceService attendance, PortalNotifier notifier) =>
        {
            if (body.Status is not (AttendanceStatus.Present or AttendanceStatus.Late or AttendanceStatus.Absent or Auto))
            {
                return ApiErrors.BadRequest("invalid_status");
            }
            if (!TryParseIfMatch(http.Request.Headers.IfMatch.ToString(), out var seenVersion))
            {
                return ApiErrors.Error("precondition_required", StatusCodes.Status428PreconditionRequired);
            }
            var me = user.Id();
            var session = await db.Sessions.Include(s => s.Class).SingleOrDefaultAsync(s => s.Id == id && s.Class!.LecturerId == me);
            var student = await StudentsOfClass(db, session?.ClassId ?? 0).SingleOrDefaultAsync(u => u.Id == studentId);
            if (session is null || student is null)
            {
                return ApiErrors.NotFound();
            }

            // Pemeriksaan 1 (murah, menangkap hampir semua kasus): versi sekarang = versi yang dilihat dosen?
            var row = await db.AttendanceRecords.SingleOrDefaultAsync(a => a.SessionId == id && a.StudentId == studentId);
            if ((row?.Version ?? 0) != seenVersion)
            {
                return Stale();
            }
            // Pemeriksaan 2 (di database, menutup celah antara baca dan simpan): EF menambahkan
            // "AND xmin = <versi>" pada UPDATE/DELETE; baris baru yang keburu dibuat Edge melanggar indeks unik.
            try
            {
                if (body.Status == Auto)
                {
                    // Satu transaksi: bila hitung ulangnya gagal, override dosen tidak ikut hilang.
                    await using var transaction = await db.Database.BeginTransactionAsync();
                    if (row is not null)
                    {
                        db.AttendanceRecords.Remove(row);
                        await db.SaveChangesAsync();
                    }
                    await attendance.RebuildAsync(id); // keputusan kembali ke catatan Edge (bila ada)
                    await transaction.CommitAsync();
                }
                else
                {
                    if (row is null)
                    {
                        row = new AttendanceRecord { SessionId = id, StudentId = studentId, Status = "" };
                        db.AttendanceRecords.Add(row);
                    }
                    row.Status = body.Status;
                    row.IsManual = true;
                    row.EventId = null;
                    row.SeenAt = null;
                    row.DecidedAt = DateTimeOffset.UtcNow;
                    row.DecidedById = me;
                    await db.SaveChangesAsync();
                }
            }
            catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException ||
                                               ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return Stale();
            }

            var fresh = await db.AttendanceRecords.AsNoTracking().SingleOrDefaultAsync(a => a.SessionId == id && a.StudentId == studentId);
            await notifier.AttendanceAsync(me, new AttendanceMessage(id, session.Class!.CourseName, studentId, student.Username,
                student.Name, fresh?.Status ?? "", fresh?.IsManual ?? false, fresh?.SeenAt, fresh?.EventId));
            return Results.Ok(new
            {
                StudentId = studentId,
                fresh?.Status,
                IsManual = fresh?.IsManual ?? false,
                fresh?.SeenAt,
                Etag = ETagOf(fresh?.Version ?? 0),
            });
        });

        // Bukti foto catatan di sesi saya (hadir maupun spoof).
        lecturer.MapGet("/events/{id:long}/evidence", async (long id, ClaimsPrincipal user, AppDb db) =>
        {
            var me = user.Id();
            var jpeg = await db.AttendanceEvents.Where(e => e.Id == id && e.Session!.Class!.LecturerId == me)
                .Select(e => e.EvidenceJpeg).SingleOrDefaultAsync();
            return jpeg is null ? ApiErrors.NotFound() : Results.File(jpeg, "image/jpeg");
        });

        lecturer.MapGet("/spoofs", async (int? limit, ClaimsPrincipal user, AppDb db) =>
        {
            var me = user.Id();
            return await Spoofs(db, me, Math.Clamp(limit ?? 20, 1, 200)).ToListAsync();
        });
    }

    // Dipasang di grup /api/student.
    public static void MapStudentAttendance(this RouteGroupBuilder student)
    {
        // Riwayat: semua sesi kelas di KRS (disetujui) semester ini yang sudah mulai, terbaru dulu, per halaman
        // ({"items":[...],"next_cursor":"..."}; halaman berikutnya: ?cursor=<next_cursor>).
        student.MapGet("/attendance", async (string? cursor, int? limit, ClaimsPrincipal user, AppDb db, Campus campus) =>
        {
            if (!Cursor.TryParse(cursor, out var after))
            {
                return ApiErrors.BadRequest("invalid_cursor");
            }
            var size = Paging.Size(limit);
            var me = user.Id();
            var now = DateTimeOffset.UtcNow;
            var query = MySessions(db, me, campus.Term).Where(s => s.StartsAt <= now);
            if (after is { } c)
            {
                query = query.Where(s => s.StartsAt < c.At || (s.StartsAt == c.At && s.Id < c.Id));
            }
            var rows = await query
                .OrderByDescending(s => s.StartsAt).ThenByDescending(s => s.Id)
                .Take(size + 1)
                .Select(s => new
                {
                    SessionId = s.Id,
                    s.Class!.CourseCode,
                    s.Class.CourseName,
                    RoomCode = s.Room!.Code,
                    s.StartsAt,
                    s.EndsAt,
                    Record = db.AttendanceRecords.Where(a => a.SessionId == s.Id && a.StudentId == me)
                        .Select(a => new { a.Status, a.IsManual, a.SeenAt, a.EventId }).FirstOrDefault(),
                })
                .ToListAsync();
            var items = rows.Select(r => new
            {
                r.SessionId,
                r.CourseCode,
                r.CourseName,
                r.RoomCode,
                r.StartsAt,
                r.EndsAt,
                // Sudah selesai tanpa catatan = tidak hadir; masih berlangsung tanpa catatan = null (belum).
                Status = r.Record?.Status ?? (r.EndsAt < now ? AttendanceStatus.Absent : null),
                IsManual = r.Record?.IsManual ?? false,
                r.Record?.SeenAt,
                r.Record?.EventId,
            }).ToList();
            return Results.Ok(Paging.ToPage(items, size, r => new Cursor(r.StartsAt, r.SessionId)));
        });

        student.MapGet("/attendance/{eventId:long}/evidence", async (long eventId, ClaimsPrincipal user, AppDb db) =>
        {
            var nrp = user.FindFirstValue(ClaimTypes.Name);
            var jpeg = await db.AttendanceEvents.Where(e => e.Id == eventId && e.Nrp == nrp)
                .Select(e => e.EvidenceJpeg).SingleOrDefaultAsync();
            return jpeg is null ? ApiErrors.NotFound() : Results.File(jpeg, "image/jpeg");
        });
    }

    // ------------------------------------------------------------------ etag baris presensi

    // Etag = versi baris (xmin) dalam tanda kutip, format ETag HTTP. Belum ada baris = "0".
    private static string ETagOf(uint version) => $"\"{version}\"";

    private static bool TryParseIfMatch(string header, out uint version)
    {
        version = 0;
        return header.Length > 2 && header[0] == '"' && header[^1] == '"' &&
               uint.TryParse(header.AsSpan(1, header.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out version);
    }

    private static IResult Stale() => ApiErrors.Error("stale_record", StatusCodes.Status412PreconditionFailed);

    // ------------------------------------------------------------------ kueri bersama

    // Mahasiswa yang KRS-nya (disetujui) memuat kelas ini.
    public static IQueryable<User> StudentsOfClass(AppDb db, int classId) =>
        db.KrsItems.Where(i => i.ClassId == classId && i.Plan!.Status == KrsStatus.Approved).Select(i => i.Plan!.Student!);

    // Sesi dari kelas-kelas di KRS (disetujui) mahasiswa ini pada semester itu.
    public static IQueryable<Session> MySessions(AppDb db, int studentId, string term) =>
        db.Sessions.Where(s => db.KrsItems.Any(i => i.ClassId == s.ClassId && i.Plan!.StudentId == studentId &&
                                                    i.Plan.Term == term && i.Plan.Status == KrsStatus.Approved));

    // Catatan spoof di sesi-sesi kelas dosen ini, terbaru dulu.
    public static IQueryable<SpoofMessage> Spoofs(AppDb db, int lecturerId, int limit) =>
        db.AttendanceEvents.Where(e => e.Kind == EventKinds.Spoof && e.Session!.Class!.LecturerId == lecturerId)
            .OrderByDescending(e => e.OccurredAt).Take(limit)
            .Select(e => new SpoofMessage(e.Id, db.Rooms.Where(r => r.Id == e.RoomId).Select(r => r.Code).First(),
                e.SessionId, e.Session!.Class!.CourseName, e.OccurredAt, e.LiveScore));
}
