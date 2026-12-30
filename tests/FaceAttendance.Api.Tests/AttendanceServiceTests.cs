using FaceAttendance.Api.Features.Attendance;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FaceAttendance.Api.Tests;

// Hitung ulang satu sesi belum punya endpoint, jadi service-nya dipanggil langsung.
[Collection(ApiCollection.Name)]
public class AttendanceServiceTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rebuild_RecreatesDecisionFromEvents()
    {
        var sessionId = await SessionWithDecisionAsync(AttendanceStatus.Late); // sengaja salah: catatannya tepat waktu

        await using var scope = api.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AttendanceService>().RebuildAsync(sessionId);

        Assert.Equal([AttendanceStatus.Present], await DecisionsAsync(sessionId));
    }

    [Fact]
    public async Task Rebuild_SavingFails_KeepsOldDecision()
    {
        var sessionId = await SessionWithDecisionAsync(AttendanceStatus.Present);

        await using var failing = api.FailingOnInsertOf<AttendanceRecord>();
        await using var scope = failing.Services.CreateAsyncScope();
        var attendance = scope.ServiceProvider.GetRequiredService<AttendanceService>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => attendance.RebuildAsync(sessionId));
        Assert.Equal([AttendanceStatus.Present], await DecisionsAsync(sessionId));
    }

    private async Task<string[]> DecisionsAsync(int sessionId)
    {
        await using var scope = api.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDb>().AttendanceRecords
            .Where(a => a.SessionId == sessionId).Select(a => a.Status).ToArrayAsync(Ct);
    }

    // Satu sesi yang sedang berjalan, satu mahasiswa yang terlihat tepat saat mulai, dan satu keputusan.
    private async Task<int> SessionWithDecisionAsync(string status)
    {
        await using var scope = api.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var id = Guid.NewGuid().ToString("N")[..12];
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);

        var room = new Room { Code = id, Name = "Ruang uji" };
        var lecturer = new User { Username = "L" + id, Name = "Dosen uji", Role = Roles.Lecturer, PasswordHash = "" };
        var student = new User { Username = "S" + id, Name = "Mahasiswa uji", Role = Roles.Student, PasswordHash = "" };
        var device = new Device { Name = "Edge uji", TokenHash = Guid.NewGuid().ToByteArray(), Room = room, CreatedAt = start };
        db.AddRange(room, lecturer, student, device);
        await db.SaveChangesAsync(Ct);

        var session = new Session
        {
            Class = new Class { Term = "uji", CourseCode = id, CourseName = "Mata kuliah uji", Group = "A", LecturerId = lecturer.Id },
            LocalDate = DateOnly.FromDateTime(start.UtcDateTime),
            RoomId = room.Id,
            StartsAt = start,
            EndsAt = start.AddHours(1),
            LateMinutes = 15,
            Kind = SessionKinds.Extra,
        };
        var seen = new AttendanceEvent
        {
            EventId = Guid.CreateVersion7(),
            DeviceId = device.Id,
            Kind = EventKinds.Identified,
            Nrp = student.Username,
            OccurredAt = start,
            GalleryVersion = "empty",
            EvidenceJpeg = [0xFF, 0xD8, 0xFF],
            ReceivedAt = start,
            RoomId = room.Id,
            Session = session,
        };
        db.Add(new AttendanceRecord
        {
            Session = session,
            StudentId = student.Id,
            Status = status,
            Event = seen,
            SeenAt = start,
            DecidedAt = start,
        });
        await db.SaveChangesAsync(Ct);
        return session.Id;
    }
}
