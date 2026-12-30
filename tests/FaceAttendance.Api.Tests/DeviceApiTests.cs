using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FaceAttendance.Api.Features.Gallery;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Face;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FaceAttendance.Api.Tests;

// Kontrak Edge diuji dari luar: permintaan HTTP sungguhan, server sungguhan, database sungguhan.
// Tes ini jalan dengan satu perintah (dotnet test), tanpa server yang harus dinyalakan dulu,
// dan setiap kegagalan menunjuk ke satu nama tes.
[Collection(ApiCollection.Name)]
public class DeviceApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Health_IsHealthy()
    {
        var response = await api.Factory.CreateClient().GetAsync("/health", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DeviceEndpoint_WithoutToken_IsUnauthorizedProblem()
    {
        var response = await api.Factory.CreateClient().GetAsync("/api/device/gallery", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("unauthorized", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Ingest_SameEventTwice_SecondIsDuplicate()
    {
        var device = await DeviceClientAsync();
        var batch = new
        {
            events = new[]
            {
                new
                {
                    event_id = Guid.CreateVersion7().ToString(),
                    kind = "spoof",
                    occurred_at = DateTimeOffset.UtcNow.ToString("O"),
                    similarity = 0.0,
                    live_score = -9.5,
                    tracklet_id = 1,
                    gallery_version = "empty",
                    evidence_jpeg = Convert.ToBase64String([0xFF, 0xD8, 0xFF]),
                },
            },
        };

        // Kiriman yang sama dua kali = Edge mengulang karena jawaban pertama hilang di jaringan.
        var first = await device.PostAsJsonAsync("/api/device/attendance-events", batch, Ct);
        var second = await device.PostAsJsonAsync("/api/device/attendance-events", batch, Ct);

        Assert.Equal("accepted", await FirstReceiptAsync(first));
        Assert.Equal("duplicate", await FirstReceiptAsync(second));
    }

    [Fact]
    public async Task Gallery_SameVersion_IsNotModified()
    {
        var device = await DeviceClientAsync();
        var first = await device.GetAsync("/api/device/gallery", Ct);
        first.EnsureSuccessStatusCode();
        var etag = first.Headers.ETag;
        Assert.NotNull(etag);

        using var again = new HttpRequestMessage(HttpMethod.Get, "/api/device/gallery");
        again.Headers.IfNoneMatch.Add(etag);
        var second = await device.SendAsync(again, Ct);

        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
    }

    [Fact]
    public async Task Enrollment_SubmittedAgain_SupersedesPendingOne()
    {
        var device = await DeviceClientAsync();
        var nrp = await StudentAsync();

        (await device.PostAsJsonAsync("/api/device/enrollments", Enrollment(nrp), Ct)).EnsureSuccessStatusCode();
        (await device.PostAsJsonAsync("/api/device/enrollments", Enrollment(nrp), Ct)).EnsureSuccessStatusCode();

        // Terbaru dulu: yang kedua menunggu dosen wali, yang pertama digantikan tetapi tidak dihapus.
        Assert.Equal(["submitted", "superseded"], await EnrollmentStatusesAsync(nrp));
    }

    [Fact]
    public async Task Enrollment_SubmittedConcurrently_LeavesOnePending()
    {
        var device = await DeviceClientAsync();
        var nrp = await StudentAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => device.PostAsJsonAsync("/api/device/enrollments", Enrollment(nrp), Ct)));

        // Yang kalah cepat diminta mengulang (503), bukan error 500, dan tidak meninggalkan apa pun.
        Assert.All(responses, r => Assert.True(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.ServiceUnavailable));
        Assert.Single(await EnrollmentStatusesAsync(nrp), "submitted");
    }

    [Fact]
    public async Task Gallery_ApprovedConcurrently_PublishesLatestVersion()
    {
        var device = await DeviceClientAsync();
        var admin = AdminClient();
        var ids = new List<int>();
        for (var i = 0; i < 8; i++)
        {
            var created = await device.PostAsJsonAsync("/api/device/enrollments", Enrollment(await StudentAsync()), Ct);
            ids.Add((await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("enrollment_id").GetInt32());
        }

        var approvals = await Task.WhenAll(ids.Select(id => admin.PostAsync($"/api/admin/enrollments/{id}/approve", null, Ct)));

        // Versi yang tercatat di server (dibandingkan dengan laporan Edge) = versi isi galeri yang diunduh.
        Assert.All(approvals, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        await using var scope = api.Factory.Services.CreateAsyncScope();
        var gallery = scope.ServiceProvider.GetRequiredService<GalleryPublisher>();
        Assert.Equal(GalleryRules.ComputeVersion(await gallery.EntriesAsync(Ct)), await gallery.CurrentVersionAsync(Ct));
    }

    [Fact]
    public async Task Enrollment_SavingFails_KeepsPendingOne()
    {
        var device = await DeviceClientAsync();
        var nrp = await StudentAsync();
        (await device.PostAsJsonAsync("/api/device/enrollments", Enrollment(nrp), Ct)).EnsureSuccessStatusCode();

        await using var failing = api.FailingOnInsertOf<Enrollment>();
        var failingDevice = failing.CreateClient();
        failingDevice.DefaultRequestHeaders.Authorization = device.DefaultRequestHeaders.Authorization;
        var response = await failingDevice.PostAsJsonAsync("/api/device/enrollments", Enrollment(nrp), Ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(["submitted"], await EnrollmentStatusesAsync(nrp));
    }

    private HttpClient AdminClient()
    {
        var admin = api.Factory.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Admin-Key", ApiFixture.AdminKey);
        return admin;
    }

    // Mahasiswa baru dengan NRP acak; hasilnya NRP itu.
    private async Task<string> StudentAsync()
    {
        var nrp = Random.Shared.NextInt64(1_000_000_000, 9_999_999_999).ToString(CultureInfo.InvariantCulture);
        var user = new { username = nrp, name = "Mahasiswa uji", role = Roles.Student, password = "kata-sandi-uji" };
        (await AdminClient().PostAsJsonAsync("/api/admin/users", user, Ct)).EnsureSuccessStatusCode();
        return nrp;
    }

    // Isi unggahan Edge yang sah: lima pose dengan embedding kosong berukuran benar.
    private object Enrollment(string nrp) => new
    {
        nrp,
        model_sha256 = api.Factory.Services.GetRequiredService<IOptions<FaceOptions>>().Value.ModelSha256,
        poses = GalleryRules.Poses.Select(pose => new
        {
            pose,
            embedding = Convert.ToBase64String(new byte[GalleryRules.EmbeddingBytes]),
        }),
    };

    private async Task<string?[]> EnrollmentStatusesAsync(string nrp)
    {
        var all = await AdminClient().GetFromJsonAsync<JsonElement>("/api/admin/enrollments", Ct);
        return [.. all.EnumerateArray()
            .Where(e => e.GetProperty("nrp").GetString() == nrp)
            .Select(e => e.GetProperty("status").GetString())];
    }

    // Ruang + perangkat baru lewat endpoint admin; hasilnya klien yang membawa token perangkat itu.
    private async Task<HttpClient> DeviceClientAsync()
    {
        var admin = AdminClient();
        var room = "T" + Guid.NewGuid().ToString("N")[..8];
        (await admin.PostAsJsonAsync("/api/admin/rooms", new { code = room, name = "Ruang uji" }, Ct)).EnsureSuccessStatusCode();
        var created = await admin.PostAsJsonAsync("/api/admin/devices", new { name = "Edge uji", room_code = room }, Ct);
        created.EnsureSuccessStatusCode();
        var token = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();

        var device = api.Factory.CreateClient();
        device.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return device;
    }

    private static async Task<string?> FirstReceiptAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return body.GetProperty("receipts")[0].GetProperty("result").GetString();
    }
}
