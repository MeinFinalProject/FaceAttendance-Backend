using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FaceAttendance.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;

namespace FaceAttendance.Infrastructure.Face;

// Satu wajah hasil SCRFD: skor, kotak [x1, y1, x2, y2], lima landmark [x, y] x 5. Koordinat foto asli.
public sealed record DetectedFace(float Score, float[] Box, float[] Landmarks)
{
    public float Width => Box[2] - Box[0];
}

// Hasil pemeriksaan satu foto: dipakai untuk umpan balik langsung di browser.
public sealed record FaceAnalysis(int FaceCount, DetectedFace? Face, double Brightness, FacePose Pose);

// Pipeline wajah Edge, versi server: SCRFD (cari wajah + landmark) -> ArcFace (embedding), di GPU bila ada
// (DirectML), di CPU bila tidak. Konstanta di bawah sama dengan Edge; jangan diubah sendiri-sendiri, nanti
// embedding web dan Edge tidak bisa dibandingkan lagi.
public sealed class FaceExtractor : IDisposable
{
    private const int DetSize = 640;
    private const float ScoreThreshold = 0.5F;
    private const float NmsThreshold = 0.4F;
    private const float MinCountedWidth = 40; // wajah lebih kecil dari ini (poster, orang jauh) tidak dihitung
    private const int ArcSize = 112;
    private static readonly int[] Strides = [8, 16, 32];

    // Posisi lima landmark pada crop ArcFace 112x112 (template standar InsightFace).
    private static readonly double[] ArcTemplate =
        [38.2946, 51.6963, 73.5318, 51.5014, 56.0252, 71.7366, 41.5493, 92.3655, 70.7299, 92.2041];

    private const string Cpu = "CPU";

    private readonly InferenceSession? _detector;
    private readonly InferenceSession? _embedder;

    // Satu sesi DirectML hanya boleh menjalankan satu Run pada satu waktu; permintaan lain menunggu di sini.
    // Sesi CPU boleh dipakai banyak thread sekaligus, jadi kunci ini hanya dipakai saat di GPU.
    private readonly Lock _gpuGate = new();

    public bool Available => _detector is not null && _embedder is not null;
    public string ModelSha256 { get; } = "";
    public string Problem { get; } = "";
    public string Device { get; } = "";

    public FaceExtractor(IOptions<FaceOptions> options, IHostEnvironment env, ILogger<FaceExtractor> log)
    {
        // Folder model relatif terhadap folder proyek (dotnet run) atau folder program (hasil publish).
        var face = options.Value;
        var name = face.ModelDir;
        var dir = Path.Combine(env.ContentRootPath, name);
        if (!Directory.Exists(dir))
        {
            dir = Path.Combine(AppContext.BaseDirectory, name);
        }
        var detPath = Path.Combine(dir, "det_10g.onnx");
        var arcPath = Path.Combine(dir, "w600k_r50.onnx");
        if (!File.Exists(detPath) || !File.Exists(arcPath))
        {
            Problem = $"model wajah tidak ditemukan di {dir}";
            log.LogWarning("Pendaftaran wajah web nonaktif: {Problem}", Problem);
            return;
        }
        using (var file = File.OpenRead(arcPath))
        {
            ModelSha256 = Convert.ToHexStringLower(SHA256.HashData(file));
        }
        if (!string.Equals(ModelSha256, face.ModelSha256, StringComparison.OrdinalIgnoreCase))
        {
            Problem = "SHA-256 w600k_r50.onnx berbeda dengan Face:ModelSha256";
            log.LogWarning("Pendaftaran wajah web nonaktif: {Problem}", Problem);
            return;
        }
        (_detector, _embedder, Device) = Load(detPath, arcPath, face.UseGpu, log);

        // Pemanasan: inferensi pertama jauh lebih lambat (GPU menyusun shader, memori dialokasikan).
        // Dilakukan sekarang dengan gambar kosong, supaya bukan mahasiswa pertama yang menunggu.
        var clock = Stopwatch.StartNew();
        Run(_detector!, new float[3 * DetSize * DetSize], DetSize, DetSize);
        Run(_embedder!, new float[3 * ArcSize * ArcSize], ArcSize, ArcSize);
        log.LogInformation("Model wajah siap di {Device} (pemanasan {Ms} ms)", Device, clock.ElapsedMilliseconds);
    }

    // Coba GPU dulu, jatuh ke CPU bila gagal. Tiga sebab yang wajar:
    //   EntryPointNotFoundException : paket CPU (build Linux) tidak punya DirectML sama sekali
    //   OnnxRuntimeException        : paket DirectML ada, tetapi tidak ada GPU DirectX 12 atau driver menolak
    //   DllNotFoundException        : pustaka native tidak ikut terpasang
    private static (InferenceSession Detector, InferenceSession Embedder, string Device) Load(
        string detPath, string arcPath, bool useGpu, ILogger log)
    {
        if (useGpu)
        {
            InferenceSession? detector = null;
            try
            {
                // Dua syarat DirectML: tanpa "memory pattern" dan eksekusi berurutan (bukan paralel antar-node).
                using var gpu = new SessionOptions { EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL };
                gpu.AppendExecutionProvider_DML(0); // 0 = adapter grafis bawaan Windows
                detector = new InferenceSession(detPath, gpu);
                return (detector, new InferenceSession(arcPath, gpu), "GPU (DirectML)");
            }
            catch (Exception ex) when (ex is OnnxRuntimeException or EntryPointNotFoundException or DllNotFoundException)
            {
                detector?.Dispose();
                log.LogWarning("GPU tidak bisa dipakai, model wajah jalan di CPU: {Reason}", ex.Message);
            }
        }
        return (new InferenceSession(detPath), new InferenceSession(arcPath), Cpu);
    }

    public void Dispose()
    {
        _detector?.Dispose();
        _embedder?.Dispose();
    }

    // Cari semua wajah, ambil yang terbesar, ukur kecerahan dan arahnya.
    public FaceAnalysis Analyze(RgbImage image)
    {
        var faces = Detect(image);
        var counted = faces.Count(f => f.Width >= MinCountedWidth);
        var face = faces.MaxBy(f => f.Width);
        if (face is null)
        {
            return new FaceAnalysis(0, null, 0, default);
        }
        return new FaceAnalysis(Math.Max(counted, 1), face, image.Brightness(face.Box), FaceQuality.PoseOf(face.Landmarks));
    }

    // Embedding 512 float (sudah dinormalisasi L2, ditulis sebagai byte little-endian) + crop 112x112.
    public (byte[] Embedding, RgbImage Crop) Embed(RgbImage image, float[] landmarks)
    {
        var dstToSrc = Warp.AlignToTemplate(landmarks, ArcTemplate);
        var tensor = Warp.ToTensor(image, dstToSrc, ArcSize, ArcSize, fill: false, 1 / 127.5F, -1F);
        var output = Run(_embedder!, tensor, ArcSize, ArcSize)[0].Data;
        var norm = MathF.Sqrt(output.Sum(v => v * v));
        var embedding = output.Select(v => v / norm).ToArray();
        return (MemoryMarshal.AsBytes(embedding.AsSpan()).ToArray(), Warp.ToImage(tensor, ArcSize, ArcSize, 1 / 127.5F, -1F));
    }

    private List<DetectedFace> Detect(RgbImage image)
    {
        // Letterbox kiri-atas: perkecil/perbesar dengan rasio tetap sampai sisi terpanjang 640.
        double ratio = (double)image.Height / image.Width;
        int rw, rh;
        if (ratio > 1.0)
        {
            rh = DetSize;
            rw = (int)(DetSize / ratio);
        }
        else
        {
            rw = DetSize;
            rh = (int)(DetSize * ratio);
        }
        double sx = (double)rw / image.Width, sy = (double)rh / image.Height;
        var tensor = Warp.ToTensor(image, [1 / sx, 0, 0, 0, 1 / sy, 0], DetSize, DetSize, fill: true, 1 / 128F, -127.5F / 128F);

        // SCRFD mengeluarkan 9 tensor: (skor, kotak, landmark) x 3 stride. Dikenali dari bentuknya:
        // jumlah baris = (640/stride)^2 x 2 anchor, lebar baris = 1 (skor), 4 (kotak), 10 (landmark).
        var levels = new Dictionary<(int Stride, int Columns), float[]>();
        foreach (var (data, columns) in Run(_detector!, tensor, DetSize, DetSize))
        {
            var rows = data.Length / columns;
            foreach (var stride in Strides)
            {
                if (rows == (DetSize / stride) * (DetSize / stride) * 2)
                {
                    levels[(stride, columns)] = data;
                }
            }
        }

        var found = new List<DetectedFace>();
        foreach (var stride in Strides)
        {
            if (!levels.TryGetValue((stride, 1), out var scores) || !levels.TryGetValue((stride, 4), out var boxes) ||
                !levels.TryGetValue((stride, 10), out var points))
            {
                continue;
            }
            var fw = DetSize / stride;
            for (int i = 0; i < scores.Length; i++)
            {
                if (scores[i] < ScoreThreshold)
                {
                    continue;
                }
                var cell = i / 2;                       // dua anchor per sel grid
                float cx = cell % fw * stride, cy = cell / fw * stride;
                var box = new[]
                {
                    (float)((cx - boxes[i * 4] * stride) / sx), (float)((cy - boxes[i * 4 + 1] * stride) / sy),
                    (float)((cx + boxes[i * 4 + 2] * stride) / sx), (float)((cy + boxes[i * 4 + 3] * stride) / sy),
                };
                var marks = new float[10];
                for (int j = 0; j < 5; j++)
                {
                    marks[2 * j] = (float)((cx + points[i * 10 + 2 * j] * stride) / sx);
                    marks[2 * j + 1] = (float)((cy + points[i * 10 + 2 * j + 1] * stride) / sy);
                }
                found.Add(new DetectedFace(scores[i], box, marks));
            }
        }

        // NMS: dari skor tertinggi, buang kotak yang tumpang-tindih > 0,4 dengan kotak yang sudah dipilih.
        var kept = new List<DetectedFace>();
        foreach (var face in found.OrderByDescending(f => f.Score))
        {
            if (kept.All(k => Iou(k.Box, face.Box) <= NmsThreshold))
            {
                kept.Add(face);
            }
        }
        return kept;
    }

    private static float Iou(float[] a, float[] b)
    {
        var iw = Math.Max(0, Math.Min(a[2], b[2]) - Math.Max(a[0], b[0]));
        var ih = Math.Max(0, Math.Min(a[3], b[3]) - Math.Max(a[1], b[1]));
        var inter = iw * ih;
        var union = (a[2] - a[0]) * (a[3] - a[1]) + (b[2] - b[0]) * (b[3] - b[1]) - inter;
        return union > 0 ? inter / union : 0;
    }

    // Jalankan model dengan satu input NCHW; kembalikan setiap output sebagai (data, lebar baris terakhir).
    private List<(float[] Data, int Columns)> Run(InferenceSession session, float[] tensor, int width, int height)
    {
        if (Device == Cpu)
        {
            return RunOnce(session, tensor, width, height);
        }
        lock (_gpuGate)
        {
            return RunOnce(session, tensor, width, height);
        }
    }

    private static List<(float[] Data, int Columns)> RunOnce(InferenceSession session, float[] tensor, int width, int height)
    {
        using var input = OrtValue.CreateTensorValueFromMemory(tensor, [1, 3, height, width]);
        using var options = new RunOptions();
        using var outputs = session.Run(options, [session.InputNames[0]], [input], session.OutputNames);
        var result = new List<(float[], int)>(outputs.Count);
        foreach (var output in outputs)
        {
            var shape = output.GetTensorTypeAndShape().Shape;
            result.Add((output.GetTensorDataAsSpan<float>().ToArray(), (int)shape[^1]));
        }
        return result;
    }
}
