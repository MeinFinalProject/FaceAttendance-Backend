using FaceAttendance.Api.Features.Devices;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Face;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FaceAttendance.Api.Features.Enrollments;

public sealed record EnrollmentPoseDto(string? Pose, string? Embedding, string? CropPng);

public sealed record EnrollmentRequest(string? Nrp, string? ModelSha256, List<EnrollmentPoseDto>? Poses);

// Jalur kedua pendaftaran wajah: mode daftar di aplikasi Edge (operator di depan kamera pintu).
// Embedding sudah dihitung Edge; server hanya memeriksa dan menyimpannya sebagai "submitted".
public static class DeviceEnrollmentEndpoint
{
    // POST /api/device/enrollments
    public static void MapDeviceEnrollment(this RouteGroupBuilder device)
    {
        device.MapPost("/enrollments", async (EnrollmentRequest body, HttpContext http, AppDb db, IOptions<FaceOptions> face) =>
        {
            var nrp = body.Nrp?.Trim() ?? "";
            if (!Nrp.IsValid(nrp) || body.Poses is not { Count: 5 } poses)
            {
                return ApiErrors.BadRequest("invalid_enrollment");
            }

            var parsed = new List<EnrollmentPose>();
            foreach (var p in poses)
            {
                if (p.Pose is null || !GalleryRules.Poses.Contains(p.Pose) ||
                    !Wire.TryDecodeBase64(p.Embedding, out var embedding) || embedding.Length != GalleryRules.EmbeddingBytes)
                {
                    return ApiErrors.BadRequest("invalid_enrollment");
                }
                var crop = Wire.TryDecodeBase64(p.CropPng, out var png) ? png : null; // crop boleh kosong
                parsed.Add(new EnrollmentPose { Pose = p.Pose, Embedding = embedding, CropPng = crop });
            }
            if (parsed.Select(p => p.Pose).Distinct().Count() != 5)
            {
                return ApiErrors.BadRequest("invalid_enrollment"); // ada pose ganda
            }
            var studentId = await db.Users.Where(u => u.Username == nrp && u.Role == Roles.Student)
                .Select(u => (int?)u.Id).SingleOrDefaultAsync();
            if (studentId is null)
            {
                return ApiErrors.Error("unknown_nrp", StatusCodes.Status404NotFound);
            }
            // Embedding dari model lain tidak bisa dibandingkan dengan galeri: tolak sejak awal.
            if (!string.Equals(body.ModelSha256, face.Value.ModelSha256, StringComparison.OrdinalIgnoreCase))
            {
                return ApiErrors.Error("model_mismatch", StatusCodes.Status422UnprocessableEntity);
            }

            // Pengajuan lama mahasiswa ini yang belum diputuskan diganti oleh yang baru. Keduanya satu transaksi:
            // ExecuteUpdateAsync langsung menulis ke database, jadi tanpa transaksi, kegagalan saat menyimpan yang
            // baru akan meninggalkan mahasiswa tanpa pengajuan yang menunggu.
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Enrollments.Where(e => e.StudentId == studentId && e.Status == EnrollmentStatus.Submitted)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, EnrollmentStatus.Superseded));

            var now = DateTimeOffset.UtcNow;
            var enrollment = new Enrollment
            {
                StudentId = studentId.Value,
                Status = EnrollmentStatus.Submitted,
                Source = EnrollmentSources.Device,
                ModelSha256 = body.ModelSha256!.ToLowerInvariant(),
                DeviceId = DeviceAuth.Current(http).Id,
                CreatedAt = now,
                SubmittedAt = now,
                Poses = parsed,
            };
            db.Enrollments.Add(enrollment);
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Pengajuan lain untuk mahasiswa ini tersimpan pada saat yang sama. Tidak ada yang berubah di sini.
                http.Response.Headers.RetryAfter = "1";
                return ApiErrors.Error("retry", StatusCodes.Status503ServiceUnavailable);
            }
            await transaction.CommitAsync();
            return Results.Json(
                new { EnrollmentId = enrollment.Id, enrollment.Status },
                statusCode: StatusCodes.Status201Created);
        });
    }
}
