using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace FaceAttendance.Api.Tests;

// Kontrak Edge diuji dari luar: permintaan HTTP sungguhan, server sungguhan, database sungguhan.
// Bedanya dengan smoke.ps1: tes ini jalan dengan satu perintah (dotnet test), tanpa server yang
// harus dinyalakan dulu, dan setiap kegagalan menunjuk ke satu nama tes.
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

    // Ruang + perangkat baru lewat endpoint admin; hasilnya klien yang membawa token perangkat itu.
    private async Task<HttpClient> DeviceClientAsync()
    {
        var admin = api.Factory.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Admin-Key", ApiFixture.AdminKey);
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
