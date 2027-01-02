namespace FaceAttendance.Domain;

// Arah wajah dari lima landmark SCRFD (urutan: mata kiri-gambar, mata kanan-gambar, hidung,
// mulut kiri-gambar, mulut kanan-gambar).
//   Yaw   = geser hidung ke samping, dibagi jarak dua mata. ~0 = menghadap kamera.
//           Negatif = hidung ke kiri GAMBAR = mahasiswa menoleh ke KANAN-nya (gambar kamera asli,
//           belum dicerminkan; pratinjau di browser boleh dicerminkan, yang dikirim tetap asli).
//   Pitch = letak hidung di antara garis mata (0) dan garis mulut (1). ~0,45 = lurus;
//           lebih kecil = mendongak, lebih besar = menunduk.
// Angka ambang di bawah diukur dari 50 foto pendaftaran data\enroll (10 mahasiswa x 5 pose).
public readonly record struct FacePose(double Yaw, double Pitch);

public static class FaceQuality
{
    public const double MinFaceWidth = 80;    // sama dengan gerbang minFaceWidth di Edge
    public const double MinBrightness = 40;   // rata-rata kecerahan (0-255) di dalam kotak wajah
    public const double DefaultPitch = 0.47;  // dipakai bila pose frontal belum ada

    // Kode masalah yang dikirim ke browser; browser menerjemahkannya jadi petunjuk.
    public const string NoFace = "no_face";
    public const string ManyFaces = "many_faces";
    public const string TooSmall = "too_small";
    public const string TooDark = "too_dark";
    public const string WrongPose = "wrong_pose";

    public static FacePose PoseOf(float[] landmarks)
    {
        var eyeX = (landmarks[0] + landmarks[2]) / 2;
        var eyeY = (landmarks[1] + landmarks[3]) / 2;
        var mouthY = (landmarks[7] + landmarks[9]) / 2;
        var eyeDistance = Math.Max(1e-3, Math.Abs(landmarks[2] - landmarks[0]));
        var eyeToMouth = Math.Max(1e-3, mouthY - eyeY);
        return new FacePose((landmarks[4] - eyeX) / eyeDistance, (landmarks[5] - eyeY) / eyeToMouth);
    }

    // null = foto layak untuk pose yang diminta. frontalPitch = pitch pose frontal mahasiswa ini
    // (atas/bawah diukur relatif terhadapnya, karena bentuk wajah tiap orang berbeda).
    public static string? Check(int faceCount, double faceWidth, double brightness, FacePose pose, string requested, double? frontalPitch)
    {
        if (faceCount == 0) return NoFace;
        if (faceCount > 1) return ManyFaces;
        if (faceWidth < MinFaceWidth) return TooSmall;
        if (brightness < MinBrightness) return TooDark;
        return IsPose(pose, requested, frontalPitch ?? DefaultPitch) ? null : WrongPose;
    }

    private static bool IsPose(FacePose p, string requested, double reference) => requested switch
    {
        "frontal" => Math.Abs(p.Yaw) <= 0.15 && p.Pitch is >= 0.30 and <= 0.70,
        "right" => p.Yaw <= -0.25,
        "left" => p.Yaw >= 0.25,
        "up" => Math.Abs(p.Yaw) < 0.25 && p.Pitch <= reference - 0.12,
        "down" => Math.Abs(p.Yaw) < 0.25 && p.Pitch >= reference + 0.12,
        _ => false,
    };
}
