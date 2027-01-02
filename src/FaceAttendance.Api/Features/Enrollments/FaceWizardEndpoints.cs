using System.Security.Claims;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Face;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FaceAttendance.Api.Features.Enrollments;

// Foto dari kamera browser: base64 JPEG (boleh dengan awalan data:image/jpeg;base64, dari canvas).
public sealed record FacePhoto(string? Pose, string? Image);

// Hasil pemeriksaan satu foto. Issue null = layak. Box dan ukuran gambar dikirim supaya browser bisa
// menggambar kotak wajah di atas video (umpan balik langsung, "adaptif").
public sealed record FaceCheck(
    string? Issue, int FaceCount, float[]? Box, double FaceWidth, double Brightness, double Yaw, double Pitch,
    int ImageWidth, int ImageHeight);

// Wizard pendaftaran wajah di portal mahasiswa:
//   1. Browser menyalakan kamera dan mengirim foto kecil ~2x per detik ke /face/check -> server menjawab
//      apa yang kurang (tidak ada wajah, terlalu kecil, terlalu gelap, arah belum sesuai). Tidak disimpan.
//   2. Saat layak, browser mengirim foto ke PUT /face/poses/{pose} -> server memeriksa ulang, menghitung
//      embedding dengan model yang sama dengan Edge, dan menyimpannya ke pendaftaran "draft".
//   3. Lima pose lengkap -> POST /face/submit -> "submitted", menunggu dosen wali.
public static class FaceWizardEndpoints
{
    private const int MaxImageChars = 5_000_000; // ~3,7 MB JPEG; foto kamera 1280x720 jauh di bawahnya

    public static void MapFaceWizard(this RouteGroupBuilder student)
    {
        student.MapGet("/face", async (ClaimsPrincipal user, AppDb db, FaceExtractor face) =>
        {
            var me = user.Id();
            var mine = await db.Enrollments.Where(e => e.StudentId == me && e.Status != EnrollmentStatus.Superseded)
                .OrderByDescending(e => e.Id)
                .Select(e => new { e.Id, e.Status, e.Note, e.SubmittedAt, e.DecidedAt, Poses = e.Poses.Select(p => p.Pose).ToList() })
                .ToListAsync();
            var latestDecided = mine.FirstOrDefault(e => e.Status is EnrollmentStatus.Approved or EnrollmentStatus.Rejected);
            return Results.Ok(new
            {
                Available = face.Available,
                RequiredPoses = GalleryRules.Poses,
                FaceQuality.MinFaceWidth,
                DraftPoses = mine.FirstOrDefault(e => e.Status == EnrollmentStatus.Draft)?.Poses ?? [],
                SubmittedAt = mine.FirstOrDefault(e => e.Status == EnrollmentStatus.Submitted)?.SubmittedAt,
                ApprovedAt = mine.FirstOrDefault(e => e.Status == EnrollmentStatus.Approved)?.DecidedAt,
                // Catatan penolakan hanya relevan bila penolakan itu keputusan terakhir.
                RejectedNote = latestDecided?.Status == EnrollmentStatus.Rejected ? latestDecided.Note : null,
            });
        });

        student.MapPost("/face/check", async (FacePhoto body, ClaimsPrincipal user, AppDb db, FaceExtractor face) =>
        {
            var (check, _, problem) = await AnalyzeAsync(body, user.Id(), db, face);
            return problem ?? Results.Ok(check);
        });

        student.MapPut("/face/poses/{pose}", async (string pose, FacePhoto body, ClaimsPrincipal user, AppDb db, FaceExtractor face) =>
        {
            var me = user.Id();
            var (check, decoded, problem) = await AnalyzeAsync(body with { Pose = pose }, me, db, face);
            if (problem is not null)
            {
                return problem;
            }
            if (check!.Issue is not null)
            {
                return Results.UnprocessableEntity(check); // 422: foto terbaca, tetapi belum layak
            }
            var (embedding, crop) = face.Embed(decoded!.Image, decoded.Face.Landmarks);

            var draft = await db.Enrollments.Include(e => e.Poses)
                .SingleOrDefaultAsync(e => e.StudentId == me && e.Status == EnrollmentStatus.Draft);
            if (draft is null)
            {
                draft = new Enrollment
                {
                    StudentId = me,
                    Status = EnrollmentStatus.Draft,
                    Source = EnrollmentSources.Web,
                    ModelSha256 = face.ModelSha256,
                    CreatedAt = DateTimeOffset.UtcNow,
                };
                db.Enrollments.Add(draft);
            }
            draft.Poses.RemoveAll(p => p.Pose == pose); // ambil ulang pose yang sama = ganti
            draft.Poses.Add(new EnrollmentPose
            {
                Pose = pose,
                Embedding = embedding,
                CropPng = crop.EncodePng(),
                FaceWidth = check.FaceWidth,
                Yaw = check.Yaw,
                Pitch = check.Pitch,
            });
            await db.SaveChangesAsync();
            return Results.Ok(new { Pose = pose, check.FaceWidth, DraftPoses = draft.Poses.Select(p => p.Pose).ToList() });
        });

        student.MapGet("/face/poses/{pose}/crop", async (string pose, ClaimsPrincipal user, AppDb db) =>
        {
            var me = user.Id();
            var png = await db.EnrollmentPoses
                .Where(p => p.Pose == pose && p.Enrollment!.StudentId == me && p.Enrollment.Status != EnrollmentStatus.Superseded)
                .OrderByDescending(p => p.EnrollmentId).Select(p => p.CropPng).FirstOrDefaultAsync();
            return png is null ? ApiErrors.NotFound() : Results.File(png, "image/png");
        });

        student.MapDelete("/face/draft", async (ClaimsPrincipal user, AppDb db) =>
        {
            var me = user.Id();
            await db.Enrollments.Where(e => e.StudentId == me && e.Status == EnrollmentStatus.Draft).ExecuteDeleteAsync();
            return Results.NoContent();
        });

        student.MapPost("/face/submit", async (HttpContext http, ClaimsPrincipal user, AppDb db) =>
        {
            var me = user.Id();
            var draft = await db.Enrollments.Include(e => e.Poses)
                .SingleOrDefaultAsync(e => e.StudentId == me && e.Status == EnrollmentStatus.Draft);
            if (draft is null || GalleryRules.Poses.Any(pose => draft.Poses.All(p => p.Pose != pose)))
            {
                return ApiErrors.BadRequest("poses_incomplete");
            }
            // Pengajuan lama yang belum diputuskan diganti oleh yang baru, dalam satu transaksi: ExecuteUpdateAsync
            // langsung menulis ke database, jadi kegagalan sesudahnya tidak boleh meninggalkan setengah perubahan.
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Enrollments.Where(e => e.StudentId == me && e.Status == EnrollmentStatus.Submitted)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, EnrollmentStatus.Superseded));
            draft.Status = EnrollmentStatus.Submitted;
            draft.SubmittedAt = DateTimeOffset.UtcNow;
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Edge mengirim pengajuan mahasiswa ini pada saat yang sama. Draf tetap utuh, tinggal diajukan lagi.
                http.Response.Headers.RetryAfter = "1";
                return ApiErrors.Error("retry", StatusCodes.Status503ServiceUnavailable);
            }
            await transaction.CommitAsync();
            return Results.Ok(new { EnrollmentId = draft.Id, draft.Status });
        });
    }

    private sealed record Decoded(RgbImage Image, DetectedFace Face);

    // Baca foto, cari wajah, nilai kelayakannya untuk pose yang diminta.
    // problem terisi = permintaan tidak bisa diproses sama sekali (jawab apa adanya).
    private static async Task<(FaceCheck? Check, Decoded? Decoded, IResult? Problem)> AnalyzeAsync(
        FacePhoto body, int studentId, AppDb db, FaceExtractor face)
    {
        if (!face.Available)
        {
            return (null, null, ApiErrors.Error("face_unavailable", StatusCodes.Status503ServiceUnavailable));
        }
        if (body.Pose is null || !GalleryRules.Poses.Contains(body.Pose))
        {
            return (null, null, ApiErrors.BadRequest("invalid_pose"));
        }
        if ((body.Image?.Length ?? 0) > MaxImageChars || !Wire.TryDecodeBase64(body.Image, out var bytes) ||
            RgbImage.Decode(bytes) is not { } image)
        {
            return (null, null, ApiErrors.BadRequest("invalid_image"));
        }

        // Atas/bawah diukur relatif terhadap pitch frontal mahasiswa ini (bila sudah diambil).
        var frontalPitch = await db.EnrollmentPoses
            .Where(p => p.Pose == "frontal" && p.Enrollment!.StudentId == studentId && p.Enrollment.Status == EnrollmentStatus.Draft)
            .Select(p => p.Pitch).FirstOrDefaultAsync();

        var analysis = face.Analyze(image);
        var issue = FaceQuality.Check(analysis.FaceCount, analysis.Face?.Width ?? 0, analysis.Brightness, analysis.Pose,
            body.Pose, frontalPitch);
        var check = new FaceCheck(issue, analysis.FaceCount, analysis.Face?.Box, analysis.Face?.Width ?? 0,
            Math.Round(analysis.Brightness, 1), Math.Round(analysis.Pose.Yaw, 3), Math.Round(analysis.Pose.Pitch, 3),
            image.Width, image.Height);
        return (check, analysis.Face is null ? null : new Decoded(image, analysis.Face), null);
    }
}
