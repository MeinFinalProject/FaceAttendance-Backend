using System.Security.Claims;
using FaceAttendance.Api.Features.Gallery;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendance.Api.Features.Enrollments;

public sealed record RejectRequest(string? Note);

// Pemeriksaan pendaftaran wajah oleh dosen wali. Dari mana pun asalnya (wizard web atau Edge),
// pendaftaran baru masuk galeri setelah disetujui di sini.
public static class EnrollmentReview
{
    // Dipasang di grup /api/advisor.
    public static void MapAdvisorEnrollments(this RouteGroupBuilder advisor)
    {
        advisor.MapGet("/enrollments", async (string? status, ClaimsPrincipal user, AppDb db) =>
        {
            var me = user.Id();
            var wanted = status ?? EnrollmentStatus.Submitted;
            return await db.Enrollments.Where(e => e.Student!.AdvisorId == me && e.Status == wanted)
                .OrderBy(e => e.SubmittedAt)
                .Select(e => new
                {
                    e.Id,
                    StudentId = e.Student!.Id,
                    Nrp = e.Student.Username,
                    e.Student.Name,
                    e.Status,
                    e.Source,
                    e.SubmittedAt,
                    e.DecidedAt,
                    e.Note,
                    Poses = e.Poses.Select(p => new { p.Pose, p.FaceWidth }).ToList(),
                })
                .ToListAsync();
        });

        advisor.MapGet("/enrollments/{id:int}/poses/{pose}/crop", async (int id, string pose, ClaimsPrincipal user, AppDb db) =>
        {
            var me = user.Id();
            var png = await db.EnrollmentPoses
                .Where(p => p.EnrollmentId == id && p.Pose == pose && p.Enrollment!.Student!.AdvisorId == me)
                .Select(p => p.CropPng).SingleOrDefaultAsync();
            return png is null ? ApiErrors.NotFound() : Results.File(png, "image/png");
        });

        advisor.MapPost("/enrollments/{id:int}/approve", async (int id, ClaimsPrincipal user, AppDb db, GalleryPublisher gallery) =>
        {
            var me = user.Id();
            var enrollment = await db.Enrollments.SingleOrDefaultAsync(e => e.Id == id && e.Student!.AdvisorId == me);
            return enrollment is null ? ApiErrors.NotFound() : await ApproveAsync(db, gallery, enrollment, me);
        });

        advisor.MapPost("/enrollments/{id:int}/reject", async (int id, RejectRequest body, ClaimsPrincipal user, AppDb db) =>
        {
            var me = user.Id();
            var enrollment = await db.Enrollments.SingleOrDefaultAsync(e => e.Id == id && e.Student!.AdvisorId == me);
            if (enrollment is null)
            {
                return ApiErrors.NotFound();
            }
            if (enrollment.Status != EnrollmentStatus.Submitted)
            {
                return ApiErrors.Conflict("not_submitted");
            }
            if (string.IsNullOrWhiteSpace(body.Note))
            {
                return ApiErrors.BadRequest("note_required");
            }
            enrollment.Status = EnrollmentStatus.Rejected;
            enrollment.Note = body.Note.Trim();
            enrollment.DecidedAt = DateTimeOffset.UtcNow;
            enrollment.DecidedById = me;
            await db.SaveChangesAsync();
            return Results.Ok(new { EnrollmentId = id, enrollment.Status });
        });
    }

    // Dipasang di grup /api/admin: untuk skrip uji (menyetujui tanpa login dosen wali).
    public static void MapEnrollmentAdmin(this RouteGroupBuilder admin)
    {
        admin.MapGet("/enrollments", async (string? status, AppDb db) =>
            await db.Enrollments.Where(e => status == null || e.Status == status).OrderByDescending(e => e.Id)
                .Select(e => new
                {
                    e.Id,
                    Nrp = e.Student!.Username,
                    e.Status,
                    e.Source,
                    e.DeviceId,
                    e.SubmittedAt,
                    e.DecidedAt,
                    Poses = e.Poses.OrderBy(p => p.Pose).Select(p => p.Pose).ToList(),
                })
                .ToListAsync());

        admin.MapPost("/enrollments/{id:int}/approve", async (int id, AppDb db, GalleryPublisher gallery) =>
        {
            var enrollment = await db.Enrollments.SingleOrDefaultAsync(e => e.Id == id);
            return enrollment is null ? ApiErrors.NotFound() : await ApproveAsync(db, gallery, enrollment, null);
        });
    }

    // Setujui -> pendaftaran approved lama mahasiswa yang sama digantikan -> galeri baru terbit -> reconcile.
    private static async Task<IResult> ApproveAsync(AppDb db, GalleryPublisher gallery, Enrollment enrollment, int? deciderId)
    {
        if (enrollment.Status != EnrollmentStatus.Submitted)
        {
            return ApiErrors.Conflict("not_submitted");
        }
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.Enrollments.Where(e => e.StudentId == enrollment.StudentId && e.Status == EnrollmentStatus.Approved)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, EnrollmentStatus.Superseded));
            enrollment.Status = EnrollmentStatus.Approved;
            enrollment.DecidedAt = DateTimeOffset.UtcNow;
            enrollment.DecidedById = deciderId;
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        var version = await gallery.PublishAsync();
        return Results.Ok(new { EnrollmentId = enrollment.Id, enrollment.Status, GalleryVersion = version });
    }
}
