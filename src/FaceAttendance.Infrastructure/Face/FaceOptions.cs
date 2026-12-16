using System.ComponentModel.DataAnnotations;

namespace FaceAttendance.Infrastructure.Face;

// Bagian "Face" di appsettings.json: model wajah yang dipakai sistem ini.
//   ModelDir    = folder model untuk wizard web (tahap 12), relatif terhadap folder proyek Api
//   ModelSha256 = sidik jari w600k_r50.onnx; galeri dan pendaftaran hanya sah untuk model ini
// Tinggal di Infrastructure karena dipakai Api (galeri, pendaftaran Edge) dan Infrastructure (FaceExtractor).
public sealed class FaceOptions
{
    public const string Section = "Face";

    [Required] public string ModelDir { get; set; } = "models";

    [Required, RegularExpression("^[0-9a-f]{64}$", ErrorMessage = "Face:ModelSha256 harus 64 huruf heksadesimal kecil")]
    public string ModelSha256 { get; set; } = "";
}
