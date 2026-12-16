using System.ComponentModel;

namespace FaceAttendance.Api.Features.Gallery;

// [ImmutableObject(true)] = janji kepada HybridCache bahwa objek ini tidak pernah diubah setelah dibuat.
// Dengan janji itu cache boleh memberikan objek YANG SAMA ke semua request; tanpa janji itu cache membuat
// salinan baru (deserialisasi) setiap kali diminta, supaya satu request tidak bisa merusak milik request lain.
[ImmutableObject(true)]
public sealed record GalleryEntryDto(string Nrp, string Pose, string Embedding);

[ImmutableObject(true)]
public sealed record GalleryDto(int Schema, string Version, string ModelSha256, IReadOnlyList<GalleryEntryDto> Entries);

public static class GalleryEndpoints
{
    // GET /api/device/gallery: galeri lengkap + ETag, atau 304 bila Edge sudah punya versi ini
    public static void MapGalleryDownload(this RouteGroupBuilder device)
    {
        device.MapGet("/gallery", async (HttpContext http, GalleryPublisher publisher, CancellationToken ct) =>
        {
            var gallery = await publisher.GetAsync(ct);
            var etag = $"\"{gallery.Version}\"";

            // ETag = "label versi" yang dibawa pulang Edge. Edge mengirimnya balik di If-None-Match;
            // kalau masih sama, cukup jawab 304 tanpa badan: hemat, terutama saat galeri sudah besar.
            if (http.Request.Headers.IfNoneMatch.ToString() == etag)
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }
            http.Response.Headers.ETag = etag;
            return Results.Ok(gallery);
        });
    }
}
