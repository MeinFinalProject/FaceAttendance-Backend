namespace FaceAttendance.Domain;

// Nilai-nilai teks yang boleh mengisi kolom status/jenis. Ditulis sekali di sini supaya salah ketik
// ("aproved") ketahuan saat build, bukan saat demo.

public static class Roles
{
    public const string Student = "student";
    public const string Lecturer = "lecturer";   // dosen pengampu; dosen wali juga dosen
}

public static class SessionKinds
{
    public const string Regular = "regular";     // dibuat otomatis dari jadwal mingguan
    public const string Moved = "moved";         // sesi reguler yang dipindah ruang/jam untuk sekali itu
    public const string Extra = "extra";         // sesi tambahan (kuliah pengganti)
}

public static class KrsStatus
{
    public const string Draft = "draft";         // mahasiswa masih memilih kelas
    public const string Submitted = "submitted"; // menunggu dosen wali
    public const string Revision = "revision";   // dikembalikan dosen wali dengan catatan
    public const string Approved = "approved";   // terkunci; kelasnya dihitung untuk presensi
}

public static class EventKinds
{
    public const string Identified = "identified"; // wajah asli dan dikenali -> NRP terisi
    public const string Spoof = "spoof";           // liveness memutuskan palsu -> NRP kosong
}

public static class AttendanceStatus
{
    public const string Present = "present";     // hadir tepat waktu
    public const string Late = "late";           // hadir, lewat toleransi terlambat
    public const string Absent = "absent";       // hanya hadir dengan override dosen (tanpa baris = tidak hadir)
}

public static class EnrollmentStatus
{
    public const string Draft = "draft";           // wizard web: pose sedang dikumpulkan
    public const string Submitted = "submitted";   // lima pose lengkap, menunggu dosen wali
    public const string Approved = "approved";     // masuk galeri
    public const string Rejected = "rejected";     // ditolak dosen wali (lihat Note)
    public const string Superseded = "superseded"; // digantikan pendaftaran yang lebih baru
}

public static class EnrollmentSources
{
    public const string Web = "web";       // wizard kamera di portal mahasiswa
    public const string Device = "device"; // mode daftar di aplikasi Edge
}

public static class Nrp
{
    // Sama dengan aturan Edge (EnrollmentStore::IsValidNrp): 1-32 huruf atau angka.
    public static bool IsValid(string nrp) => nrp.Length is > 0 and <= 32 && nrp.All(char.IsAsciiLetterOrDigit);
}
