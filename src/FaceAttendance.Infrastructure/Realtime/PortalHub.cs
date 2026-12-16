using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace FaceAttendance.Infrastructure.Realtime;

// Kanal "langsung" ke browser portal (SignalR di atas WebSocket). Browser hanya mendengar; semua
// perubahan tetap lewat endpoint HTTP biasa. Setiap pengguna masuk ke grupnya sendiri, "user:<id>",
// jadi server bisa mengirim ke orang tertentu tanpa tahu berapa tab yang ia buka.
[Authorize]
public sealed class PortalHub : Hub
{
    public static string GroupOf(int userId) => $"user:{userId}";

    public override async Task OnConnectedAsync()
    {
        var id = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (id is not null)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, GroupOf(int.Parse(id)));
        }
        await base.OnConnectedAsync();
    }
}

// Isi pesan yang dikirim ke browser (nama properti jadi snake_case, lihat Program.cs).
public sealed record AttendanceMessage(
    int SessionId,
    string CourseName,
    int StudentId,
    string Nrp,
    string StudentName,
    string Status,
    bool IsManual,
    DateTimeOffset? OccurredAt,
    long? EventId
    );

public sealed record SpoofMessage(
    long EventId,
    string RoomCode,
    int? SessionId,
    string? CourseName,
    DateTimeOffset OccurredAt,
    double LiveScore
    );

// Pembungkus IHubContext: kode lain cukup memanggil "kabari dosen ini", 
// tanpa tahu soal grup SignalR.
public sealed class PortalNotifier(IHubContext<PortalHub> hub)
{
    public const string AttendanceEvent = "attendance";
    public const string SpoofEvent = "spoof";

    public Task AttendanceAsync(int lecturerId, AttendanceMessage message) =>
        hub.Clients.Groups(PortalHub.GroupOf(lecturerId), PortalHub.GroupOf(message.StudentId)).SendAsync(AttendanceEvent, message);

    public Task SpoofAsync(int lecturerId, SpoofMessage message) =>
        hub.Clients.Group(PortalHub.GroupOf(lecturerId)).SendAsync(SpoofEvent, message);
}
