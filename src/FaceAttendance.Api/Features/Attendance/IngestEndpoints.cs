using System.Globalization;
using FaceAttendance.Api.Features.Devices;
using FaceAttendance.Api.Features.Sessions;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FaceAttendance.Api.Features.Attendance;

// Bentuk JSON kiriman Edge (satu objek di "events"). Semua properti nullable: JSON dari luar bisa saja tidak
// lengkap, jadi diperiksa sendiri satu per satu alih-alih percaya pada tipe.
public sealed record AttendanceEventDto(
    string? EventId,
    string? Kind,
    string? Nrp,
    string? OccurredAt,
    double Similarity,
    double LiveScore,
    int TrackletId,
    string? GalleryVersion,
    string? EvidenceJpeg);

public sealed record AttendanceBatch(List<AttendanceEventDto>? Events);

public sealed record Receipt(string EventId,
                            string Result,
                            string? Reason = null);

public sealed record BatchResponse(List<Receipt> Receipts);

public static class IngestEndpoints
{
    public const int MaxBatch = 50; // sama dengan batas kiriman Edge

    // POST /api/device/attendance-events
    public static void MapAttendanceIngest(this RouteGroupBuilder device)
    {
        device.MapPost("/attendance-events", async (AttendanceBatch body, HttpContext http, AppDb db,
                                                    SessionService sessions, AttendanceService attendance, Campus campus) =>
        {
            if (body.Events is not { Count: > 0 and <= MaxBatch } events)
            {
                return ApiErrors.BadRequest("invalid_batch");
            }
            var device = DeviceAuth.Current(http);

            // Dua pertanyaan ke database untuk SELURUH batch (bukan per catatan):
            //   1. event_id mana yang sudah pernah diterima?  -> duplicate
            //   2. NRP mana yang memang mahasiswa terdaftar?  -> selain itu rejected unknown_nrp
            var ids = events.Select(e => Guid.TryParse(e.EventId, out var id) ? id : Guid.Empty).ToList();
            var existing = (await db.AttendanceEvents.Where(a => ids.Contains(a.EventId))
                .Select(a => a.EventId).ToListAsync()).ToHashSet();
            var nrps = events.Select(e => e.Nrp ?? "").Distinct().ToList();
            var known = (await db.Users.Where(u => u.Role == Roles.Student && nrps.Contains(u.Username))
                .Select(u => u.Username).ToListAsync()).ToHashSet();

            var receipts = new List<Receipt>(events.Count);
            var accepted = new List<AttendanceEvent>();
            var seenInBatch = new HashSet<Guid>();
            var now = DateTimeOffset.UtcNow;
            foreach (var (e, id) in events.Zip(ids))
            {
                var kind = e.Kind ?? EventKinds.Identified; // Edge lama tidak mengirim kind
                var nrpOk = kind == EventKinds.Spoof ? string.IsNullOrEmpty(e.Nrp) : e.Nrp is not null && Nrp.IsValid(e.Nrp);
                if (id == Guid.Empty || kind is not (EventKinds.Identified or EventKinds.Spoof) || !nrpOk ||
                    !DateTimeOffset.TryParse(e.OccurredAt, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var occurredAt) ||
                    !Wire.TryDecodeBase64(e.EvidenceJpeg, out var evidence))
                {
                    receipts.Add(new Receipt(e.EventId ?? "", "rejected", "invalid_event"));
                }
                else if (existing.Contains(id) || !seenInBatch.Add(id))
                {
                    // Sudah pernah diterima: Edge mengirim ulang karena jawaban sebelumnya hilang.
                    // Dijawab "duplicate" (bukan galat) supaya Edge menandainya terkirim dan berhenti mengulang.
                    receipts.Add(new Receipt(e.EventId!, "duplicate"));
                }
                else if (kind == EventKinds.Identified && !known.Contains(e.Nrp!))
                {
                    receipts.Add(new Receipt(e.EventId!, "rejected", "unknown_nrp"));
                }
                else
                {
                    accepted.Add(new AttendanceEvent
                    {
                        EventId = id,
                        DeviceId = device.Id,
                        Kind = kind,
                        Nrp = kind == EventKinds.Spoof ? null : e.Nrp,
                        OccurredAt = occurredAt,
                        Similarity = e.Similarity,
                        LiveScore = e.LiveScore,
                        TrackletId = e.TrackletId,
                        GalleryVersion = e.GalleryVersion ?? "",
                        EvidenceJpeg = evidence,
                        ReceivedAt = now,
                        RoomId = device.RoomId,
                    });
                    receipts.Add(new Receipt(e.EventId!, "accepted"));
                }
            }

            // Sesi tanggal-tanggal itu dibuat DULU (punya SaveChanges sendiri), supaya catatan baru dan
            // keputusan presensinya tersimpan bersama dalam SATU SaveChanges di bawah: semua atau tidak sama sekali.
            foreach (var date in accepted.Select(e => AttendanceRules.LocalDate(e.OccurredAt, campus.Zone)).Distinct())
            {
                await sessions.EnsureForDateAsync(date);
            }
            db.AttendanceEvents.AddRange(accepted);
            try
            {
                await attendance.ApplyAsync(accepted, notify: true);
            }
            catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException ||
                                               ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Bentrok dengan permintaan lain pada detik yang sama (jarang sekali): batch yang sama dikirim
                // dua kali bersamaan, atau dosen meng-override baris presensi yang sedang diperbarui di sini.
                // Tidak ada yang tersimpan (SaveChanges semua-atau-tidak). Minta Edge mengulang sebentar lagi.
                http.Response.Headers.RetryAfter = "1";
                return ApiErrors.Error("retry", StatusCodes.Status503ServiceUnavailable);
            }
            return Results.Ok(new BatchResponse(receipts));
        });
    }

    // Dipasang di grup /api/admin: untuk pemeriksaan dan uji.
    public static void MapAttendanceAdmin(this RouteGroupBuilder admin)
    {
        // Terbaru dulu, per halaman: {"items":[...],"next_cursor":"..."}. Halaman berikutnya diminta dengan
        // ?cursor=<next_cursor>; next_cursor tidak ada = halaman terakhir.
        admin.MapGet("/attendance-events", async (string? nrp, string? kind, string? cursor, int? limit, AppDb db) =>
        {
            if (!Cursor.TryParse(cursor, out var after))
            {
                return ApiErrors.BadRequest("invalid_cursor");
            }
            var size = Paging.Size(limit);
            var query = db.AttendanceEvents.Where(e => (nrp == null || e.Nrp == nrp) && (kind == null || e.Kind == kind));
            if (after is { } c)
            {
                // "Sesudah kursor" dalam urutan menurun = lebih lama, atau sama waktunya tetapi Id lebih kecil.
                query = query.Where(e => e.OccurredAt < c.At || (e.OccurredAt == c.At && e.Id < c.Id));
            }
            var rows = await query
                .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id)
                .Take(size + 1) // satu lebih: penanda masih ada halaman berikutnya
                .Select(e => new
                {
                    e.Id,
                    e.EventId,
                    e.Kind,
                    e.Nrp,
                    e.OccurredAt,
                    e.Similarity,
                    e.LiveScore,
                    e.TrackletId,
                    e.GalleryVersion,
                    e.DeviceId,
                    e.RoomId,
                    e.SessionId,
                    e.ReceivedAt,
                })
                .ToListAsync();
            return Results.Ok(Paging.ToPage(rows, size, e => new Cursor(e.OccurredAt, e.Id)));
        });

        admin.MapGet("/attendance-events/{id:long}/evidence", async (long id, AppDb db) =>
        {
            var jpeg = await db.AttendanceEvents.Where(e => e.Id == id).Select(e => e.EvidenceJpeg).SingleOrDefaultAsync();
            return jpeg is null ? ApiErrors.NotFound() : Results.File(jpeg, "image/jpeg");
        });

        admin.MapGet("/attendance-records", async (int sessionId, AppDb db) =>
            await db.AttendanceRecords.Where(a => a.SessionId == sessionId).OrderBy(a => a.Student!.Username)
                .Select(a => new { Nrp = a.Student!.Username, a.Status, a.IsManual, a.SeenAt, a.EventId })
                .ToListAsync());
    }
}
