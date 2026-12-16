using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FaceAttendance.Api.Features.Shared;

namespace FaceAttendance.Api.Tests;

// Unit test murni: kursor bisa dibaca kembali persis, dan teks sembarang ditolak.
public class CursorTests
{
    [Fact]
    public void Cursor_EncodeThenParse_GivesSamePosition()
    {
        var original = new Cursor(new DateTimeOffset(2026, 12, 13, 7, 30, 0, 123, TimeSpan.Zero), 42);

        var ok = Cursor.TryParse(original.Encode(), out var parsed);

        Assert.True(ok);
        Assert.Equal<Cursor?>(original, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Cursor_Empty_IsFirstPage(string? text)
    {
        Assert.True(Cursor.TryParse(text, out var parsed));
        Assert.Null(parsed);
    }

    [Theory]
    [InlineData("bukan-kursor!")]
    [InlineData("MTIz")]          // base64url dari "123": tidak ada titik pemisah
    public void Cursor_Garbage_IsRejected(string text)
    {
        Assert.False(Cursor.TryParse(text, out _));
    }

    [Fact]
    public void ToPage_WithExtraRow_HasNextCursorAtLastShownRow()
    {
        var rows = new List<int> { 5, 4, 3 }; // size 2 + 1 baris penanda

        var page = Paging.ToPage(rows, 2, n => new Cursor(DateTimeOffset.UnixEpoch, n));

        Assert.Equal(new[] { 5, 4 }, page.Items);
        Assert.True(Cursor.TryParse(page.NextCursor, out var next));
        Assert.Equal(4, next!.Value.Id);
    }
}

// Integration test: halaman demi halaman dari endpoint sungguhan tidak pernah tumpang tindih.
[Collection(ApiCollection.Name)]
public class AdminEventPagingTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EventList_TwoPages_DoNotOverlap()
    {
        await IngestSpoofsAsync(3);
        var admin = AdminClient();

        var first = await admin.GetFromJsonAsync<JsonElement>("/api/admin/attendance-events?kind=spoof&limit=2", Ct);
        var cursor = first.GetProperty("next_cursor").GetString();
        var second = await admin.GetFromJsonAsync<JsonElement>($"/api/admin/attendance-events?kind=spoof&limit=2&cursor={cursor}", Ct);

        var firstIds = Ids(first);
        var secondIds = Ids(second);
        Assert.Equal(2, firstIds.Count);
        Assert.NotEmpty(secondIds);
        Assert.Empty(firstIds.Intersect(secondIds));
    }

    [Fact]
    public async Task EventList_GarbageCursor_IsBadRequest()
    {
        var response = await AdminClient().GetAsync("/api/admin/attendance-events?cursor=bukan-kursor!", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static List<long> Ids(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).ToList();

    private HttpClient AdminClient()
    {
        var admin = api.Factory.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Admin-Key", ApiFixture.AdminKey);
        return admin;
    }

    private async Task IngestSpoofsAsync(int count)
    {
        var admin = AdminClient();
        var room = "P" + Guid.NewGuid().ToString("N")[..8];
        (await admin.PostAsJsonAsync("/api/admin/rooms", new { code = room, name = "Ruang uji" }, Ct)).EnsureSuccessStatusCode();
        var created = await admin.PostAsJsonAsync("/api/admin/devices", new { name = "Edge uji", room_code = room }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
        var device = api.Factory.CreateClient();
        device.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var events = Enumerable.Range(0, count).Select(i => new
        {
            event_id = Guid.CreateVersion7().ToString(),
            kind = "spoof",
            occurred_at = DateTimeOffset.UtcNow.AddSeconds(-i).ToString("O"),
            similarity = 0.0,
            live_score = -9.5,
            tracklet_id = i,
            gallery_version = "empty",
            evidence_jpeg = Convert.ToBase64String([0xFF, 0xD8, 0xFF]),
        });
        (await device.PostAsJsonAsync("/api/device/attendance-events", new { events }, Ct)).EnsureSuccessStatusCode();
    }
}
