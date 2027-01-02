using System.Security.Claims;
using FaceAttendance.Api.Features.Attendance;
using FaceAttendance.Api.Features.Sessions;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendance.Api.Features.Dashboard;

// Halaman depan tiap peran. Hanya membaca; setiap angka dihitung dari tabel yang sama dengan halaman
// rinciannya, jadi dasbor tidak mungkin berbeda dengan riwayat.
public static class DashboardEndpoints
{
    // Kode tindakan yang harus dilakukan mahasiswa; frontend menerjemahkannya ke kalimat + tautan.
    public const string KrsMissing = "krs_missing";
    public const string KrsDraft = "krs_draft";
    public const string KrsRevision = "krs_revision";
    public const string FaceMissing = "face_missing";
    public const string FaceRejected = "face_rejected";

    public static void MapStudentDashboard(this RouteGroupBuilder student)
    {
        student.MapGet("/dashboard", async (ClaimsPrincipal user, AppDb db, Campus campus, SessionService sessions) =>
        {
            var me = user.Id();
            var now = DateTimeOffset.UtcNow;
            await sessions.EnsureForDateAsync(campus.Today);

            var ended = await AttendanceEndpoints.MySessions(db, me, campus.Term).Where(s => s.EndsAt < now).Select(s => s.Id).ToListAsync();
            var statuses = await db.AttendanceRecords.Where(a => a.StudentId == me && ended.Contains(a.SessionId))
                .Select(a => a.Status).ToListAsync();
            var present = statuses.Count(s => s == AttendanceStatus.Present);
            var late = statuses.Count(s => s == AttendanceStatus.Late);

            var today = campus.Today;
            var schedule = await AttendanceEndpoints.MySessions(db, me, campus.Term).Where(s => s.LocalDate == today)
                .OrderBy(s => s.StartsAt)
                .Select(s => new
                {
                    SessionId = s.Id,
                    s.Class!.CourseCode,
                    s.Class.CourseName,
                    RoomCode = s.Room!.Code,
                    s.StartsAt,
                    s.EndsAt,
                    s.Kind,
                    Status = db.AttendanceRecords.Where(a => a.SessionId == s.Id && a.StudentId == me).Select(a => a.Status).FirstOrDefault(),
                })
                .ToListAsync();

            var krsStatus = await db.KrsPlans.Where(p => p.StudentId == me && p.Term == campus.Term)
                .Select(p => p.Status).FirstOrDefaultAsync();
            var faceStatus = await FaceStatusAsync(db, me);
            var actions = new List<string>();
            if (krsStatus is null) actions.Add(KrsMissing);
            else if (krsStatus == KrsStatus.Draft) actions.Add(KrsDraft);
            else if (krsStatus == KrsStatus.Revision) actions.Add(KrsRevision);
            if (faceStatus == "none") actions.Add(FaceMissing);
            else if (faceStatus == EnrollmentStatus.Rejected) actions.Add(FaceRejected);

            return Results.Ok(new
            {
                campus.Term,
                Counts = new { Present = present, Late = late, Absent = ended.Count - present - late, Total = ended.Count },
                Today = schedule,
                KrsStatus = krsStatus,
                FaceStatus = faceStatus,
                Actions = actions,
            });
        });
    }

    public static void MapLecturerDashboard(this RouteGroupBuilder lecturer)
    {
        lecturer.MapGet("/dashboard", async (ClaimsPrincipal user, AppDb db, Campus campus, SessionService sessions) =>
        {
            var me = user.Id();
            var today = campus.Today;
            await sessions.EnsureForDateAsync(today);

            var todaySessions = await db.Sessions.Where(s => s.Class!.LecturerId == me && s.LocalDate == today)
                .OrderBy(s => s.StartsAt)
                .Select(s => new
                {
                    s.Id,
                    s.ClassId,
                    s.Class!.CourseCode,
                    s.Class.CourseName,
                    s.Class.Group,
                    RoomCode = s.Room!.Code,
                    s.Kind,
                    s.StartsAt,
                    s.EndsAt,
                    Students = db.KrsItems.Count(i => i.ClassId == s.ClassId && i.Plan!.Status == KrsStatus.Approved),
                    Present = db.AttendanceRecords.Count(a => a.SessionId == s.Id && a.Status == AttendanceStatus.Present),
                    Late = db.AttendanceRecords.Count(a => a.SessionId == s.Id && a.Status == AttendanceStatus.Late),
                })
                .ToListAsync();

            var recent = await db.AttendanceRecords
                .Where(a => a.Session!.Class!.LecturerId == me && a.Session.LocalDate == today && a.SeenAt != null)
                .OrderByDescending(a => a.SeenAt).Take(20)
                .Select(a => new
                {
                    a.SessionId,
                    a.Session!.Class!.CourseName,
                    Nrp = a.Student!.Username,
                    a.Student.Name,
                    a.Status,
                    a.IsManual,
                    a.SeenAt,
                    a.EventId,
                    Similarity = (double?)a.Event!.Similarity,
                })
                .ToListAsync();

            var term = campus.Term;
            var krsPending = await db.KrsPlans.CountAsync(p => p.Student!.AdvisorId == me && p.Term == term && p.Status == KrsStatus.Submitted);
            var facePending = await db.Enrollments.CountAsync(e => e.Student!.AdvisorId == me && e.Status == EnrollmentStatus.Submitted);

            return Results.Ok(new
            {
                Today = todaySessions,
                Recent = recent,
                Spoofs = await AttendanceEndpoints.Spoofs(db, me, 10).ToListAsync(),
                Advisor = new { KrsPending = krsPending, FacePending = facePending },
            });
        });
    }

    // Daftar mahasiswa wali beserta status KRS dan wajahnya.
    public static void MapAdvisorStudents(this RouteGroupBuilder advisor)
    {
        advisor.MapGet("/students", async (ClaimsPrincipal user, AppDb db, Campus campus) =>
        {
            var me = user.Id();
            var term = campus.Term;
            var students = await db.Users.Where(u => u.AdvisorId == me).OrderBy(u => u.Username)
                .Select(u => new
                {
                    u.Id,
                    Nrp = u.Username,
                    u.Name,
                    KrsStatus = db.KrsPlans.Where(p => p.StudentId == u.Id && p.Term == term).Select(p => p.Status).FirstOrDefault(),
                })
                .ToListAsync();
            var result = new List<object>(students.Count);
            foreach (var s in students)
            {
                result.Add(new { s.Id, s.Nrp, s.Name, s.KrsStatus, FaceStatus = await FaceStatusAsync(db, s.Id) });
            }
            return result;
        });
    }

    // Ringkasan wajah: approved (sudah di galeri) > submitted (menunggu) > rejected (ditolak, belum
    // mengajukan lagi) > none (belum pernah, atau wizard belum selesai).
    public static async Task<string> FaceStatusAsync(AppDb db, int studentId)
    {
        var statuses = await db.Enrollments.Where(e => e.StudentId == studentId).Select(e => e.Status).ToListAsync();
        if (statuses.Contains(EnrollmentStatus.Approved)) return EnrollmentStatus.Approved;
        if (statuses.Contains(EnrollmentStatus.Submitted)) return EnrollmentStatus.Submitted;
        return statuses.Contains(EnrollmentStatus.Rejected) ? EnrollmentStatus.Rejected : "none";
    }
}
