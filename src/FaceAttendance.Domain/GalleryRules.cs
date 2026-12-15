using System.Security.Cryptography;
using System.Text;

namespace FaceAttendance.Domain;

public sealed record GalleryEntry(string Nrp, string Pose, byte[] Embedding);

public static class GalleryRules
{
    // Urutan wizard: frontal dulu, karena pose atas/bawah diukur relatif terhadap frontal.
    public static readonly string[] Poses = ["frontal", "right", "left", "up", "down"];
    public const int EmbeddingBytes = 512 * sizeof(float); // 2.048 byte
    public const string EmptyVersion = "empty";

    // Versi ditentukan oleh ISI: SHA-256 dari seluruh entri yang sudah diurutkan.
    // Isi sama -> versi sama, berapa kali pun diterbitkan. Isi berubah satu angka pun -> versi baru.
    public static string ComputeVersion(IReadOnlyList<GalleryEntry> entries)
    {
        if (entries.Count == 0)
        {
            return EmptyVersion;
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in entries)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(entry.Nrp + "\n" + entry.Pose + "\n"));
            hash.AppendData(entry.Embedding);
        }
        return "g-" + Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }
}
