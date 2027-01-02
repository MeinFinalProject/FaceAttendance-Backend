using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FaceAttendance.Api.Tests;

// Optimistic concurrency pada override dosen, dari dua sisi:
//   1. database: token xmin benar-benar membuat simpanan kedua gagal (DbUpdateConcurrencyException)
//   2. HTTP: If-Match yang sudah basi ditolak 412, If-Match yang baru diterima, tanpa If-Match 428
// Ditambah satu tes transaksi: mencabut override yang gagal di tengah tidak menghilangkan keputusan dosen.
[Collection(ApiCollection.Name)]
public class AttendanceOverrideTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SameRecord_SavedFromTwoContexts_SecondSaveFails()
    {
        var seed = await SeedAsync();

        // Dua DbContext = dua request berbeda yang membaca baris yang sama pada versi yang sama.
        using var scopeA = api.Factory.Services.CreateScope();
        using var scopeB = api.Factory.Services.CreateScope();
        var dbA = scopeA.ServiceProvider.GetRequiredService<AppDb>();
        var dbB = scopeB.ServiceProvider.GetRequiredService<AppDb>();
        var rowA = await dbA.AttendanceRecords.SingleAsync(a => a.Id == seed.RecordId, Ct);
        var rowB = await dbB.AttendanceRecords.SingleAsync(a => a.Id == seed.RecordId, Ct);

        rowA.Status = AttendanceStatus.Late;
        await dbA.SaveChangesAsync(Ct);          // yang pertama menang, xmin baris berubah
        rowB.Status = AttendanceStatus.Absent;

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => dbB.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Override_WithStaleETag_IsPreconditionFailed_ThenFreshETagSucceeds()
    {
        var seed = await SeedAsync();
        var lecturer = await LoginAsync(seed.LecturerUsername);
        var staleEtag = await EtagOfAsync(lecturer, seed);

        // Edge mencatat ulang mahasiswa itu SETELAH dosen membuka daftar hadir.
        using (var scope = api.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDb>();
            var row = await db.AttendanceRecords.SingleAsync(a => a.Id == seed.RecordId, Ct);
            row.Status = AttendanceStatus.Late;
            await db.SaveChangesAsync(Ct);
        }

        var stale = await PutOverrideAsync(lecturer, seed, staleEtag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        var fresh = await PutOverrideAsync(lecturer, seed, await EtagOfAsync(lecturer, seed));
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
    }

    [Fact]
    public async Task Override_WithoutIfMatch_IsPreconditionRequired()
    {
        var seed = await SeedAsync();
        var lecturer = await LoginAsync(seed.LecturerUsername);

        var response = await PutOverrideAsync(lecturer, seed, etag: null);

        Assert.Equal((HttpStatusCode)428, response.StatusCode);
    }

    [Fact]
    public async Task Override_RestoringFails_KeepsManualDecision()
    {
        var seed = await SeedAsync();
        var lecturer = await LoginAsync(seed.LecturerUsername);
        (await PutOverrideAsync(lecturer, seed, await EtagOfAsync(lecturer, seed))).EnsureSuccessStatusCode();

        // Server kedua yang gagal saat menulis keputusan baru: override sudah dihapus, hitung ulangnya tidak jadi.
        await using var failing = api.FailingOnInsertOf<AttendanceRecord>();
        var failingLecturer = await LoginAsync(seed.LecturerUsername, failing);
        var response = await PutOverrideAsync(failingLecturer, seed, await EtagOfAsync(failingLecturer, seed), "auto");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var scope = api.Factory.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDb>().AttendanceRecords.SingleAsync(a => a.SessionId == seed.SessionId, Ct);
        Assert.True(row is { IsManual: true, Status: AttendanceStatus.Absent });
    }

    // ------------------------------------------------------------------ persiapan data

    private sealed record Seed(string LecturerUsername, int SessionId, int StudentId, long RecordId);

    // Dosen + mahasiswa lewat endpoint admin (supaya password-nya di-hash dengan benar), sisanya langsung
    // ke database: ruang, kelas, sesi yang sedang berlangsung, KRS disetujui, dan satu catatan Edge
    // beserta keputusan "hadir"-nya.
    private async Task<Seed> SeedAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var admin = api.Factory.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Admin-Key", ApiFixture.AdminKey);
        var lecturerName = "L" + suffix;
        var studentName = "S" + suffix;
        (await admin.PostAsJsonAsync("/api/admin/users", new { username = lecturerName, name = "Dosen Uji", role = Roles.Lecturer, password = Password }, Ct)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/admin/users", new { username = studentName, name = "Mahasiswa Uji", role = Roles.Student, password = Password }, Ct)).EnsureSuccessStatusCode();

        using var scope = api.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var lecturer = await db.Users.SingleAsync(u => u.Username == lecturerName, Ct);
        var student = await db.Users.SingleAsync(u => u.Username == studentName, Ct);
        var room = new Room { Code = "R" + suffix, Name = "Ruang uji" };
        db.Add(room);
        await db.SaveChangesAsync(Ct); // Id ruang dibutuhkan catatan Edge di bawah
        var cls = new Class { Term = "uji", CourseCode = "UJI", CourseName = "Kuliah Uji", Group = "A", LecturerId = lecturer.Id };
        var now = DateTimeOffset.UtcNow;
        var session = new Session
        {
            Class = cls,
            Room = room,
            LocalDate = DateOnly.FromDateTime(now.UtcDateTime),
            StartsAt = now.AddMinutes(-10),
            EndsAt = now.AddMinutes(60),
            EarlyMinutes = 15,
            LateMinutes = 15,
            Kind = SessionKinds.Extra,
        };
        var plan = new KrsPlan { StudentId = student.Id, Term = "uji", Status = KrsStatus.Approved, UpdatedAt = now };
        plan.Items.Add(new KrsItem { Class = cls });
        var seen = new AttendanceEvent
        {
            EventId = Guid.CreateVersion7(),
            Kind = EventKinds.Identified,
            Nrp = student.Username,
            OccurredAt = now,
            ReceivedAt = now,
            Device = new Device { Name = "Edge uji", TokenHash = Guid.NewGuid().ToByteArray(), Room = room, CreatedAt = now },
            RoomId = room.Id,
            Session = session,
            GalleryVersion = "empty",
            EvidenceJpeg = [0xFF, 0xD8, 0xFF],
        };
        var record = new AttendanceRecord
        {
            Session = session,
            StudentId = student.Id,
            Status = AttendanceStatus.Present,
            Event = seen,
            SeenAt = now,
            DecidedAt = now,
        };
        db.AddRange(session, plan, record);
        await db.SaveChangesAsync(Ct);
        return new Seed(lecturerName, session.Id, student.Id, record.Id);
    }

    private const string Password = "rahasia-uji-123";

    private async Task<HttpClient> LoginAsync(string username, WebApplicationFactory<Program>? server = null)
    {
        var client = (server ?? api.Factory).CreateClient(); // menyimpan cookie login seperti browser
        (await client.PostAsJsonAsync("/api/auth/login", new { username, password = Password }, Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private static async Task<string> EtagOfAsync(HttpClient lecturer, Seed seed)
    {
        var roster = await lecturer.GetFromJsonAsync<JsonElement>($"/api/lecturer/sessions/{seed.SessionId}/roster", Ct);
        var row = roster.GetProperty("students").EnumerateArray().Single(s => s.GetProperty("student_id").GetInt32() == seed.StudentId);
        return row.GetProperty("etag").GetString()!;
    }

    private static async Task<HttpResponseMessage> PutOverrideAsync(
        HttpClient lecturer, Seed seed, string? etag, string status = AttendanceStatus.Absent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/lecturer/sessions/{seed.SessionId}/attendance/{seed.StudentId}")
        {
            Content = JsonContent.Create(new { status }),
        };
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        }
        return await lecturer.SendAsync(request, Ct);
    }
}
