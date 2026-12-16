using System.Text.Json;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendance.Api.Features.Devices;

public sealed record CreateDevice(string? Name, string? RoomCode);

public sealed record SetDeviceRoom(string? RoomCode);

public static class DeviceAdminEndpoints
{
    // Dipasang di grup /api/admin (Program.cs).
    public static void MapDeviceAdmin(this RouteGroupBuilder admin)
    {
        // Daftarkan perangkat baru. Token HANYA ada di jawaban ini: salin ke data/device.json Edge.
        admin.MapPost("/devices", async (CreateDevice body, AppDb db) =>
        {
            var name = body.Name?.Trim() ?? "";
            if (name.Length == 0)
            {
                return ApiErrors.BadRequest("invalid_device");
            }
            int? roomId = null;
            if (!string.IsNullOrEmpty(body.RoomCode))
            {
                roomId = await db.Rooms.Where(r => r.Code == body.RoomCode).Select(r => (int?)r.Id).SingleOrDefaultAsync();
                if (roomId is null)
                {
                    return ApiErrors.BadRequest("unknown_room");
                }
            }
            var token = DeviceAuth.NewToken();
            var device = new Device { Name = name, TokenHash = DeviceAuth.HashToken(token), RoomId = roomId, CreatedAt = DateTimeOffset.UtcNow };
            db.Devices.Add(device);
            await db.SaveChangesAsync();
            return Results.Json(new { DeviceId = device.Id, Token = token }, statusCode: StatusCodes.Status201Created);
        });

        // Daftar perangkat beserta ruangnya dan laporan status terakhir (isi pesan status WebSocket).
        admin.MapGet("/devices", async (AppDb db) =>
        {
            var devices = await db.Devices.Include(d => d.Room).OrderBy(d => d.Id).ToListAsync();
            return devices.Select(d => new
            {
                d.Id,
                d.Name,
                RoomCode = d.Room?.Code,
                d.CreatedAt,
                d.RevokedAt,
                d.LastSeenAt,
                LastStatus = d.LastStatus is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(d.LastStatus),
            });
        });

        // Pindahkan perangkat ke ruang lain. Catatan lama tetap di ruang lamanya (RoomId disalin saat diterima).
        admin.MapPut("/devices/{id:int}/room", async (int id, SetDeviceRoom body, AppDb db) =>
        {
            var room = await db.Rooms.SingleOrDefaultAsync(r => r.Code == body.RoomCode);
            if (room is null)
            {
                return ApiErrors.BadRequest("unknown_room");
            }
            var changed = await db.Devices.Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.RoomId, room.Id));
            return changed == 1 ? Results.NoContent() : ApiErrors.NotFound();
        });

        // Cabut token (laptop hilang, token bocor). Edge dengan token ini langsung ditolak 401.
        admin.MapPost("/devices/{id:int}/revoke", async (int id, AppDb db) =>
        {
            var changed = await db.Devices.Where(d => d.Id == id && d.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, DateTimeOffset.UtcNow));
            return changed == 1 ? Results.NoContent() : ApiErrors.NotFound();
        });
    }
}
