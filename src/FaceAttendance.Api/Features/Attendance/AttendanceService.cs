using FaceAttendance.Api.Features.Sessions;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using FaceAttendance.Infrastructure.Realtime;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendance.Api.Features.Attendance;

// Mengubah catatan Edge menjadi keputusan presensi. Satu-satunya tempat keputusan dibuat, dipakai
// oleh ingest (catatan baru) dan oleh Rebuild (sesi dipindah, sesi tambahan, override dicabut).
//
// Untuk setiap catatan:
//   1. Cari sesi di ruang perangkat yang jendelanya mencakup waktu kejadian. Bila ada dua (kuliah
//      berurutan), pilih kelas yang ada di KRS mahasiswa itu; bila tetap seri, sesi yang mulai belakangan.
//   2. Spoof -> kabari dosen sesi itu. Selesai.
//   3. Identified -> hadir/terlambat menurut AttendanceRules. Yang dihitung adalah kemunculan PERTAMA:
//      catatan yang datang terlambat (mode unggah) tetapi kejadiannya lebih awal akan menggantikan.
//      Keputusan manual dosen tidak pernah ditimpa.
public sealed class AttendanceService(AppDb db,
                                      SessionService sessions,
                                      Campus campus,
                                      PortalNotifier notifier)
{
    public async Task ApplyAsync(IReadOnlyList<AttendanceEvent> events, bool notify)
    {
        if (events.Count == 0)
        {
            return;
        }
        foreach (var date in events.Select(e => AttendanceRules.LocalDate(e.OccurredAt, campus.Zone)).Distinct())
        {
            await sessions.EnsureForDateAsync(date);
        }

        var nrps = events.Where(e => e.Nrp is not null).Select(e => e.Nrp!).Distinct().ToList();
        var students = await db.Users.Where(u => u.Role == Roles.Student && nrps.Contains(u.Username))
            .ToDictionaryAsync(u => u.Username);
        var studentIds = students.Values.Select(s => s.Id).ToList();
        var krs = (await db.KrsItems
                .Where(i => studentIds.Contains(i.Plan!.StudentId) && i.Plan.Status == KrsStatus.Approved)
                .Select(i => new { i.Plan!.StudentId, i.ClassId })
                .ToListAsync())
            .Select(x => (x.StudentId, x.ClassId)).ToHashSet();

        var changed = new List<(Session Session, User Student, AttendanceRecord Row)>();
        var spoofs = new List<(Session Session, AttendanceEvent Event)>();
        var now = DateTimeOffset.UtcNow;
        foreach (var e in events.OrderBy(e => e.OccurredAt))
        {
            e.SessionId = null;
            if (e.RoomId is not int roomId)
            {
                continue; // perangkat belum dipasang di ruang mana pun
            }
            var student = e.Nrp is null ? null : students.GetValueOrDefault(e.Nrp);
            var session = (await sessions.CandidatesAsync(roomId, e.OccurredAt))
                .OrderByDescending(s => student is not null && krs.Contains((student.Id, s.ClassId)))
                .ThenByDescending(s => s.StartsAt)
                .FirstOrDefault();
            if (session is null)
            {
                continue;
            }
            e.SessionId = session.Id;
            if (e.Kind == EventKinds.Spoof)
            {
                spoofs.Add((session, e));
                continue;
            }
            if (student is null)
            {
                continue;
            }

            // Cari di objek yang sudah dimuat/ditambahkan dulu (catatan sebelumnya di batch yang sama),
            // baru ke database.
            var row = db.AttendanceRecords.Local.FirstOrDefault(a => a.SessionId == session.Id && a.StudentId == student.Id)
                      ?? await db.AttendanceRecords.FirstOrDefaultAsync(a => a.SessionId == session.Id && a.StudentId == student.Id);
            if (row is { IsManual: true } || (row is not null && row.SeenAt <= e.OccurredAt))
            {
                continue;
            }
            if (row is null)
            {
                row = new AttendanceRecord { SessionId = session.Id, StudentId = student.Id, Status = "" };
                db.AttendanceRecords.Add(row);
            }
            row.Status = AttendanceRules.Decide(session, e.OccurredAt)!;
            row.Event = e;
            row.SeenAt = e.OccurredAt;
            row.DecidedAt = now;
            changed.Add((session, student, row));
        }
        await db.SaveChangesAsync();

        if (!notify)
        {
            return;
        }
        foreach (var (session, student, row) in changed)
        {
            await notifier.AttendanceAsync(session.Class!.LecturerId, new AttendanceMessage(
                session.Id, session.Class.CourseName, student.Id, student.Username, student.Name,
                row.Status, row.IsManual, row.SeenAt, row.EventId));
        }
        foreach (var (session, e) in spoofs)
        {
            var roomCode = await db.Rooms.Where(r => r.Id == session.RoomId).Select(r => r.Code).SingleAsync();
            await notifier.SpoofAsync(session.Class!.LecturerId, new SpoofMessage(
                e.Id, roomCode, session.Id, session.Class.CourseName, e.OccurredAt, e.LiveScore));
        }
    }

    // Hitung ulang satu sesi dari nol (kecuali keputusan manual): dipakai setelah sesi dipindah ruang/jam,
    // sesi tambahan dibuat belakangan, atau override dosen dicabut.
    public async Task RebuildAsync(int sessionId)
    {
        var session = await db.Sessions.SingleAsync(s => s.Id == sessionId);
        var opens = AttendanceRules.OpensAt(session);
        // Satu transaksi: ExecuteDeleteAsync langsung menghapus di database, jadi bila hitung ulangnya gagal,
        // keputusan lama harus kembali, bukan hilang.
        await using var transaction = db.Database.CurrentTransaction is null ?
                                                                            await db.Database.BeginTransactionAsync()
                                                                            : null;
        await db.AttendanceRecords.Where(a => a.SessionId == sessionId && !a.IsManual).ExecuteDeleteAsync();
        var events = await db.AttendanceEvents
            .Where(e => e.SessionId == sessionId ||
                        (e.RoomId == session.RoomId && e.OccurredAt >= opens && e.OccurredAt <= session.EndsAt))
            .ToListAsync();
        await ApplyAsync(events, notify: false);
        if (transaction is not null)
        {
            await transaction.CommitAsync();
        }
    }
}
