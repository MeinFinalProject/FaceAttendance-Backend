using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FaceAttendance.Api.Features.Sessions;

// Sesi kuliah per tanggal dibuat dari jadwal mingguan, "secukupnya": hanya untuk tanggal yang
// dibutuhkan (hari ini oleh SessionGenerator, atau tanggal catatan Edge yang baru masuk).
public sealed class SessionService(AppDb db, Campus campus)
{
    public async Task EnsureForDateAsync(DateOnly date)
    {
        var missing = await db.Schedules
            .Where(s => s.Day == date.DayOfWeek && !db.Sessions.Any(x => x.ScheduleId == s.Id && x.LocalDate == date))
            .ToListAsync();
        if (missing.Count == 0)
        {
            return;
        }
        var created = missing.Select(s => FromSchedule(s, date)).ToList();
        db.Sessions.AddRange(created);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Request lain membuat sesi yang sama pada saat bersamaan: miliknya yang dipakai,
            // milik kita dilepas dari DbContext supaya tidak dicoba disimpan lagi.
            foreach (var session in created)
            {
                db.Entry(session).State = EntityState.Detached;
            }
        }
    }

    public Session FromSchedule(Schedule schedule, DateOnly date) => new()
    {
        ClassId = schedule.ClassId,
        ScheduleId = schedule.Id,
        LocalDate = date,
        RoomId = schedule.RoomId,
        StartsAt = AttendanceRules.ToUtc(date, schedule.Start, campus.Zone),
        EndsAt = AttendanceRules.ToUtc(date, schedule.End, campus.Zone),
        EarlyMinutes = schedule.EarlyMinutes,
        LateMinutes = schedule.LateMinutes,
        Kind = SessionKinds.Regular,
    };

    // Sesi di ruang itu yang jendela presensinya mencakup waktu itu. Bisa lebih dari satu bila dua
    // kuliah berurutan di ruang yang sama (akhir sesi pertama bertumpuk dengan "buka" sesi kedua).
    public async Task<List<Session>> CandidatesAsync(int roomId, DateTimeOffset at)
    {
        var latestStart = at.AddHours(6); // tidak ada toleransi "buka lebih awal" selama 6 jam
        var near = await db.Sessions.Include(s => s.Class)
            .Where(s => s.RoomId == roomId && s.EndsAt >= at && s.StartsAt <= latestStart)
            .ToListAsync();
        return near.Where(s => AttendanceRules.IsInWindow(s, at)).ToList();
    }
}

// Layanan latar: setiap 10 menit memastikan sesi hari ini sudah ada, supaya dasbor dan rekap
// "tidak hadir" tetap benar walaupun belum ada satu pun catatan Edge hari itu.
public sealed class SessionGenerator(IServiceScopeFactory scopes, ILogger<SessionGenerator> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var campus = scope.ServiceProvider.GetRequiredService<Campus>();
                await scope.ServiceProvider.GetRequiredService<SessionService>().EnsureForDateAsync(campus.Today);
            }
            catch (Exception ex) when (ex is DbUpdateException or NpgsqlException or InvalidOperationException)
            {
                log.LogWarning(ex, "Gagal membuat sesi hari ini; dicoba lagi 10 menit lagi.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
