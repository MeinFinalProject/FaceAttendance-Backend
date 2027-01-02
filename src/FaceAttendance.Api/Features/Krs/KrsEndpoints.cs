using System.Security.Claims;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendance.Api.Features.Krs;

public sealed record SaveKrs(List<int>? ClassIds);

public sealed record ReviseKrs(string? Note);

// KRS = daftar kelas yang diambil mahasiswa di satu semester. Alurnya:
//   draft --(mahasiswa ajukan)--> submitted --(dosen wali setujui)--> approved
//                                     \--(dosen wali kembalikan + catatan)--> revision --(ajukan lagi)--> ...
// Hanya KRS approved yang dihitung untuk presensi: daftar hadir dosen, rekap mahasiswa.
public static class KrsEndpoints
{
    // Dipasang di grup /api/student.
    public static void MapStudentKrs(this RouteGroupBuilder student)
    {
        // KRS saya + semua kelas yang ditawarkan semester ini (untuk dipilih).
        student.MapGet("/krs", async (ClaimsPrincipal user, AppDb db, Campus campus) =>
        {
            var me = user.Id();
            var plan = await db.KrsPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.StudentId == me && p.Term == campus.Term);
            var offered = await OfferedClasses(db, campus.Term);
            return Results.Ok(new
            {
                campus.Term,
                plan?.Status,
                plan?.Note,
                plan?.UpdatedAt,
                ClassIds = plan?.Items.Select(i => i.ClassId).Order().ToList() ?? [],
                Offered = offered,
            });
        });

        student.MapPut("/krs", async (SaveKrs body, ClaimsPrincipal user, AppDb db, Campus campus) =>
        {
            var me = user.Id();
            var ids = (body.ClassIds ?? []).Distinct().ToList();
            if (await db.Classes.CountAsync(c => ids.Contains(c.Id) && c.Term == campus.Term) != ids.Count)
            {
                return ApiErrors.BadRequest("invalid_class");
            }
            var plan = await db.KrsPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.StudentId == me && p.Term == campus.Term);
            if (plan is null)
            {
                plan = new KrsPlan { StudentId = me, Term = campus.Term, Status = KrsStatus.Draft };
                db.KrsPlans.Add(plan);
            }
            else if (plan.Status is not (KrsStatus.Draft or KrsStatus.Revision))
            {
                return ApiErrors.Conflict("krs_locked"); // sudah diajukan/disetujui: tidak bisa diubah sendiri
            }
            plan.Items = ids.Select(id => new KrsItem { ClassId = id }).ToList();
            plan.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        student.MapPost("/krs/submit", async (ClaimsPrincipal user, AppDb db, Campus campus) =>
        {
            var me = user.Id();
            var plan = await db.KrsPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.StudentId == me && p.Term == campus.Term);
            if (plan is null || plan.Items.Count == 0)
            {
                return ApiErrors.BadRequest("krs_empty");
            }
            if (plan.Status is not (KrsStatus.Draft or KrsStatus.Revision))
            {
                return ApiErrors.Conflict("krs_locked");
            }
            if (!await db.Users.AnyAsync(u => u.Id == me && u.AdvisorId != null))
            {
                return ApiErrors.Conflict("no_advisor");
            }
            plan.Status = KrsStatus.Submitted;
            plan.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }

    // Dipasang di grup /api/advisor. Dosen wali hanya bisa menyentuh KRS mahasiswa walinya sendiri.
    public static void MapAdvisorKrs(this RouteGroupBuilder advisor)
    {
        advisor.MapGet("/krs/{studentId:int}", async (int studentId, ClaimsPrincipal user, AppDb db, Campus campus) =>
        {
            var me = user.Id();
            var student = await db.Users.SingleOrDefaultAsync(u => u.Id == studentId && u.AdvisorId == me);
            if (student is null)
            {
                return ApiErrors.NotFound();
            }
            var plan = await db.KrsPlans.Include(p => p.Items).ThenInclude(i => i.Class).ThenInclude(c => c!.Lecturer)
                .SingleOrDefaultAsync(p => p.StudentId == studentId && p.Term == campus.Term);
            return Results.Ok(new
            {
                Student = new { student.Id, Nrp = student.Username, student.Name },
                campus.Term,
                plan?.Status,
                plan?.Note,
                plan?.UpdatedAt,
                Classes = plan?.Items.Select(i => new
                {
                    i.ClassId,
                    i.Class!.CourseCode,
                    i.Class.CourseName,
                    i.Class.Group,
                    Lecturer = i.Class.Lecturer!.Name,
                }).OrderBy(c => c.CourseCode).ToList(),
            });
        });

        advisor.MapPost("/krs/{studentId:int}/approve", async (int studentId, ClaimsPrincipal user, AppDb db, Campus campus) =>
            await DecideAsync(db, user.Id(), studentId, campus.Term, KrsStatus.Approved, null));

        advisor.MapPost("/krs/{studentId:int}/revise", async (int studentId, ReviseKrs body, ClaimsPrincipal user, AppDb db, Campus campus) =>
            string.IsNullOrWhiteSpace(body.Note)
                ? ApiErrors.BadRequest("note_required")
                : await DecideAsync(db, user.Id(), studentId, campus.Term, KrsStatus.Revision, body.Note.Trim()));
    }

    // Approve hanya dari submitted. Revise boleh dari submitted atau approved (membuka kunci KRS).
    private static async Task<IResult> DecideAsync(AppDb db, int advisorId, int studentId, string term, string status, string? note)
    {
        var plan = await db.KrsPlans.SingleOrDefaultAsync(p => p.StudentId == studentId && p.Term == term && p.Student!.AdvisorId == advisorId);
        if (plan is null)
        {
            return ApiErrors.NotFound();
        }
        var allowed = status == KrsStatus.Approved
            ? plan.Status == KrsStatus.Submitted
            : plan.Status is KrsStatus.Submitted or KrsStatus.Approved;
        if (!allowed)
        {
            return ApiErrors.Conflict("krs_not_submitted");
        }
        plan.Status = status;
        plan.Note = note;
        plan.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        return Results.Ok(new { StudentId = studentId, plan.Status, plan.Note });
    }

    private static async Task<object> OfferedClasses(AppDb db, string term)
    {
        var classes = await db.Classes.Include(c => c.Lecturer).Where(c => c.Term == term)
            .OrderBy(c => c.CourseCode).ThenBy(c => c.Group).ToListAsync();
        var ids = classes.Select(c => c.Id).ToList();
        var schedules = await db.Schedules.Include(s => s.Room).Where(s => ids.Contains(s.ClassId)).ToListAsync();
        return classes.Select(c => new
        {
            c.Id,
            c.CourseCode,
            c.CourseName,
            c.Group,
            Lecturer = c.Lecturer!.Name,
            Schedules = schedules.Where(s => s.ClassId == c.Id).Select(s => new
            {
                Day = s.Day == DayOfWeek.Sunday ? 7 : (int)s.Day,
                Start = s.Start.ToString("HH:mm"),
                End = s.End.ToString("HH:mm"),
                RoomCode = s.Room!.Code,
            }),
        }).ToList();
    }
}
