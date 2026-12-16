using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FaceAttendance.Api.Features.Gallery;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Infrastructure.Persistence;
using FaceAttendance.Infrastructure.Realtime;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendance.Api.Features.Devices;

// GET /api/device/channel (upgrade WebSocket): status dari Edge, status_ack dan reconcile dari server
//
// Satu request HTTP yang "berubah wujud" menjadi sambungan dua arah dan hidup selama Edge tersambung
// (bisa berjam-jam). Isinya satu loop: tunggu pesan dari Edge -> tanggapi -> tunggu lagi.
public static class DeviceChannelEndpoint
{
    public static void MapDeviceChannel(this IEndpointRouteBuilder app)
    {
        app.Map("/api/device/channel", async (HttpContext http, AppDb db, DeviceChannels channels, GalleryPublisher gallery) =>
        {
            if (!http.WebSockets.IsWebSocketRequest)
            {
                return ApiErrors.Error("websocket_required", StatusCodes.Status400BadRequest);
            }
            var device = await DeviceAuth.AuthenticateAsync(http, db); // token diperiksa SEBELUM upgrade
            if (device is null)
            {
                return ApiErrors.Error("unauthorized", StatusCodes.Status401Unauthorized);
            }

            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            var connection = new DeviceChannels.Connection(device.Id, socket);
            var key = channels.Add(connection);
            try
            {
                await ReceiveLoopAsync(connection, db, gallery, http.RequestAborted);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                // Edge putus tanpa salam penutup (kabel dicabut, laptop mati): hal biasa, bukan galat.
            }
            finally
            {
                channels.Remove(key);
            }
            return Results.Empty;
        });
    }

    private static async Task ReceiveLoopAsync(DeviceChannels.Connection connection, AppDb db, GalleryPublisher gallery,
                                               CancellationToken cancel)
    {
        var buffer = new byte[4096];
        while (connection.Socket.State == WebSocketState.Open)
        {
            // Satu pesan bisa datang dalam beberapa potongan; kumpulkan sampai EndOfMessage.
            using var message = new MemoryStream();
            WebSocketReceiveResult part;
            do
            {
                part = await connection.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancel);
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    await connection.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cancel);
                    return;
                }
                message.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);

            await HandleMessageAsync(connection, Encoding.UTF8.GetString(message.ToArray()), db, gallery, cancel);
        }
    }

    private static async Task HandleMessageAsync(DeviceChannels.Connection connection, string text, AppDb db,
                                                 GalleryPublisher gallery, CancellationToken cancel)
    {
        string? type;
        string? reportedVersion;
        try
        {
            using var json = JsonDocument.Parse(text);
            type = json.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            reportedVersion = json.RootElement.TryGetProperty("gallery_version", out var v) ? v.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return; // pesan rusak (bukan JSON, atau "type" bukan teks) diabaikan, kanal tetap hidup
        }
        if (type != "status")
        {
            return;
        }

        // Simpan laporan terakhir. ExecuteUpdate = UPDATE langsung tanpa memuat objeknya dulu, jadi
        // DbContext yang hidup lama di request ini tidak menumpuk objek.
        await db.Devices.Where(d => d.Id == connection.DeviceId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.LastSeenAt, DateTimeOffset.UtcNow)
                .SetProperty(d => d.LastStatus, text), cancel);
        await DeviceChannels.SendAsync(connection, DeviceChannels.StatusAck, cancel);

        // Versi galeri Edge berbeda dengan versi yang berlaku -> suruh Edge mengambil galeri.
        // Inilah yang membuat pembaruan yang terlewat saat kanal putus tetap tersusul.
        if (reportedVersion != await gallery.CurrentVersionAsync())
        {
            await DeviceChannels.SendAsync(connection, DeviceChannels.Reconcile, cancel);
        }
    }
}
