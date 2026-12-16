using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;

namespace FaceAttendance.Infrastructure.Realtime;

// Daftar kanal WebSocket Edge yang sedang terbuka (satu per Edge yang tersambung). Singleton: satu daftar
// untuk seluruh aplikasi, dipakai bersama oleh endpoint kanal dan oleh GalleryPublisher.
public sealed class DeviceChannels
{
    public const string StatusAck = """{"type":"status_ack"}""";
    public const string Reconcile = """{"type":"reconcile"}""";

    public sealed class Connection(int deviceId, WebSocket socket)
    {
        public int DeviceId { get; } = deviceId;
        public WebSocket Socket { get; } = socket;
        // WebSocket tidak boleh dikirimi dua pesan pada saat bersamaan (misalnya status_ack dari loop
        // penerima dan reconcile dari GalleryPublisher). Kunci ini membuat keduanya antre.
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    private readonly ConcurrentDictionary<Guid, Connection> _open = new();

    public Guid Add(Connection connection)
    {
        var key = Guid.NewGuid();
        _open[key] = connection;
        return key;
    }

    public void Remove(Guid key) => _open.TryRemove(key, out _);

    public static async Task SendAsync(Connection connection, string json, CancellationToken cancel)
    {
        await connection.SendLock.WaitAsync(cancel);
        try
        {
            await connection.Socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), WebSocketMessageType.Text, true, cancel);
        }
        finally
        {
            connection.SendLock.Release();
        }
    }

    // Galeri baru terbit: kabari semua Edge. Kanal yang sudah mati dilewati (dibersihkan loop penerimanya).
    public async Task BroadcastReconcileAsync()
    {
        foreach (var connection in _open.Values)
        {
            try
            {
                await SendAsync(connection, Reconcile, CancellationToken.None);
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }
    }
}
