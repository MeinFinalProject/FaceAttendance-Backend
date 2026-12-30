using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Face;
using FaceAttendance.Infrastructure.Persistence;
using FaceAttendance.Infrastructure.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;

namespace FaceAttendance.Api.Features.Gallery;

// Galeri = semua pose dari pendaftaran yang berstatus approved. Tidak ada tabel galeri terpisah:
// galeri SELALU dibangun dari pendaftaran, jadi tidak mungkin keduanya berbeda isi.
public sealed class GalleryPublisher(AppDb db, DeviceChannels channels, HybridCache cache, IOptions<FaceOptions> face)
{
    // Ukuran galeri terbesar yang diterima cache. Batas bawaan HybridCache 1 MB sudah terlewati pada sekitar
    // 70 mahasiswa (lima pose, kira-kira 3 KB per pose), lalu setiap pembangunan galeri mencatat error di log.
    // 32 MB cukup untuk sekitar 2.200 mahasiswa.
    public const long MaxCachedBytes = 32 * 1024 * 1024;

    private const long PublishLock = 1; // nomor kunci penerbitan galeri; bebas, asal tidak dipakai kunci lain

    // Entri lama (versi yang sudah lewat) tidak pernah diminta lagi; setelah selang ini cache membuangnya.
    private static readonly HybridCacheEntryOptions CacheEntry = new()
    {
        Expiration = TimeSpan.FromHours(1),
        LocalCacheExpiration = TimeSpan.FromHours(1),
    };

    // Galeri siap kirim, dari cache. Kunci cache memuat nomor versi yang sedang berlaku (satu baris kecil di
    // GalleryStates). Begitu PublishAsync mencatat versi baru, kuncinya ikut berubah: permintaan berikutnya
    // tidak menemukan apa-apa di kunci baru, lalu membangun galeri baru dari database. Galeri lama tidak perlu
    // "dihapus" dari cache, jadi tidak ada celah waktu cache sempat terisi galeri lama sesudah persetujuan.
    //
    // Bila sepuluh Edge meminta bersamaan saat cache kosong (semua baru saja dikabari "galeri berubah"),
    // HybridCache menjalankan BuildAsync sekali saja; sembilan lainnya menunggu hasil yang sama.
    public async Task<GalleryDto> GetAsync(CancellationToken ct = default)
    {
        var key = $"gallery:{await CurrentVersionAsync(ct)}";
        return await cache.GetOrCreateAsync(key, async token => await BuildAsync(token), CacheEntry, cancellationToken: ct);
    }

    public async Task<List<GalleryEntry>> EntriesAsync(CancellationToken ct = default) =>
        await db.EnrollmentPoses
            .Where(p => p.Enrollment!.Status == EnrollmentStatus.Approved)
            .OrderBy(p => p.Enrollment!.Student!.Username).ThenBy(p => p.Pose)
            .Select(p => new GalleryEntry(p.Enrollment!.Student!.Username, p.Pose, p.Embedding))
            .ToListAsync(ct);

    public async Task<string> CurrentVersionAsync(CancellationToken ct = default) =>
        (await db.GalleryStates.AsNoTracking().SingleOrDefaultAsync(g => g.Id == 1, ct))?.Version ?? GalleryRules.EmptyVersion;

    // Dipanggil setelah pendaftaran disetujui: catat versi baru, lalu kabari semua Edge yang tersambung.
    // Dua persetujuan bersamaan harus bergantian di sini. Tanpa kunci, versi yang dihitung lebih dulu bisa
    // tersimpan belakangan, lalu server terus menganggap galeri terbaru di Edge sudah basi.
    // pg_advisory_xact_lock = kunci di PostgreSQL atas sebuah angka; dilepas otomatis saat transaksi selesai.
    public async Task<string> PublishAsync()
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({PublishLock})");
        var version = GalleryRules.ComputeVersion(await EntriesAsync());
        var state = await db.GalleryStates.SingleOrDefaultAsync(g => g.Id == 1);
        if (state is null)
        {
            db.GalleryStates.Add(new GalleryState { Id = 1, Version = version, PublishedAt = DateTimeOffset.UtcNow });
        }
        else
        {
            state.Version = version;
            state.PublishedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        await channels.BroadcastReconcileAsync();
        return version;
    }

    private async Task<GalleryDto> BuildAsync(CancellationToken ct)
    {
        var entries = await EntriesAsync(ct);
        return new GalleryDto(
            Schema: 1,
            Version: GalleryRules.ComputeVersion(entries),
            ModelSha256: face.Value.ModelSha256,
            Entries: entries.Select(e => new GalleryEntryDto(e.Nrp, e.Pose, Convert.ToBase64String(e.Embedding))).ToList());
    }
}
