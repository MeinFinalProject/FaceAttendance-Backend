namespace FaceAttendance.Domain;

// Lapisan Domain: data inti sistem presensi, tanpa ketergantungan ke framework apa pun.
// Setiap kelas = satu tabel (EF Core membaca properti publiknya sebagai kolom):
//   int Id                -> primary key auto increment
//   required string X     -> kolom NOT NULL (harus diisi saat membuat objek)
//   string? X             -> kolom boleh NULL
//   byte[]                -> bytea (data biner: embedding, gambar)
//   DateTimeOffset        -> timestamptz (selalu disimpan dalam UTC)

// ------------------------------------------------------------------ orang dan tempat

// Pengguna portal: mahasiswa (Username = NRP) atau dosen (Username = NIP).
public sealed class User
{
    public int Id { get; set; }
    public required string Username { get; set; }
    public required string Name { get; set; }
    public required string Role { get; set; }          // Roles.Student / Roles.Lecturer
    public required string PasswordHash { get; set; }
    public int? AdvisorId { get; set; }                // mahasiswa: dosen walinya
    public User? Advisor { get; set; }
}

public sealed class Room
{
    public int Id { get; set; }
    public required string Code { get; set; }          // misalnya "D4-201"
    public required string Name { get; set; }
}

// Satu perangkat Edge di pintu satu ruang.
public sealed class Device
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public required byte[] TokenHash { get; set; }     // SHA-256 token; token aslinya tidak pernah disimpan
    public int? RoomId { get; set; }                   // ruang tempat perangkat dipasang
    public Room? Room { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }     // diisi = token dicabut
    public DateTimeOffset? LastSeenAt { get; set; }    // laporan status terakhir lewat WebSocket
    public string? LastStatus { get; set; }            // isi laporan status terakhir (jsonb)
}

// ------------------------------------------------------------------ akademik

// Satu kelas paralel sebuah mata kuliah di satu semester, diajar satu dosen.
public sealed class Class
{
    public int Id { get; set; }
    public required string Term { get; set; }          // misalnya "2026-Ganjil"
    public required string CourseCode { get; set; }
    public required string CourseName { get; set; }
    public required string Group { get; set; }         // misalnya "3 D4 IT A"
    public int LecturerId { get; set; }
    public User? Lecturer { get; set; }
}

// Jadwal mingguan sebuah kelas. Sesi kuliah per tanggal dibuat dari sini.
public sealed class Schedule
{
    public int Id { get; set; }
    public int ClassId { get; set; }
    public Class? Class { get; set; }
    public DayOfWeek Day { get; set; }
    public TimeOnly Start { get; set; }                // jam kampus (Campus:TimeZone)
    public TimeOnly End { get; set; }
    public int RoomId { get; set; }
    public Room? Room { get; set; }
    public int EarlyMinutes { get; set; }              // presensi sudah dibuka sekian menit sebelum mulai
    public int LateMinutes { get; set; }               // lewat sekian menit setelah mulai = terlambat
}

// Satu pertemuan nyata: tanggal, jam, dan ruang tertentu.
public sealed class Session
{
    public int Id { get; set; }
    public int ClassId { get; set; }
    public Class? Class { get; set; }
    public int? ScheduleId { get; set; }               // null = sesi tambahan
    public DateOnly LocalDate { get; set; }            // tanggal kampus, kunci unik bersama ScheduleId
    public int RoomId { get; set; }
    public Room? Room { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public int EarlyMinutes { get; set; }
    public int LateMinutes { get; set; }
    public required string Kind { get; set; }          // SessionKinds.Regular / Extra / Moved
}

// KRS satu mahasiswa di satu semester.
public sealed class KrsPlan
{
    public int Id { get; set; }
    public int StudentId { get; set; }
    public User? Student { get; set; }
    public required string Term { get; set; }
    public required string Status { get; set; }        // KrsStatus.*
    public string? Note { get; set; }                  // catatan dosen wali saat minta perbaikan
    public DateTimeOffset UpdatedAt { get; set; }
    public List<KrsItem> Items { get; set; } = [];
}

public sealed class KrsItem
{
    public int Id { get; set; }
    public int PlanId { get; set; }
    public KrsPlan? Plan { get; set; }
    public int ClassId { get; set; }
    public Class? Class { get; set; }
}

// ------------------------------------------------------------------ presensi

// Satu catatan dari Edge (satu baris outbox_presensi yang terkirim).
public sealed class AttendanceEvent
{
    public long Id { get; set; }
    public Guid EventId { get; set; }                  // UUIDv7 dari Edge; UNIK -> kunci anti-duplikat
    public int DeviceId { get; set; }
    public Device? Device { get; set; }
    public required string Kind { get; set; }          // EventKinds.Identified / Spoof
    public string? Nrp { get; set; }                   // kosong untuk Spoof
    public DateTimeOffset OccurredAt { get; set; }     // waktu kejadian (jam Edge)
    public double Similarity { get; set; }
    public double LiveScore { get; set; }
    public int TrackletId { get; set; }
    public required string GalleryVersion { get; set; }
    public required byte[] EvidenceJpeg { get; set; }  // bukti foto
    public DateTimeOffset ReceivedAt { get; set; }     // waktu server menerima (jam server)
    public int? RoomId { get; set; }                   // ruang perangkat SAAT catatan diterima
    public int? SessionId { get; set; }                // sesi di ruang itu pada waktu itu, bila ada
    public Session? Session { get; set; }
}

// Keputusan presensi: paling banyak satu per (sesi, mahasiswa). Tidak ada baris = tidak hadir.
public sealed class AttendanceRecord
{
    public long Id { get; set; }
    public int SessionId { get; set; }
    public Session? Session { get; set; }
    public int StudentId { get; set; }
    public User? Student { get; set; }
    public required string Status { get; set; }        // AttendanceStatus.Present / Late / Absent
    public bool IsManual { get; set; }                 // true = ditetapkan dosen (override), bukan oleh Edge
    public long? EventId { get; set; }                 // catatan Edge yang menjadi dasar (null bila manual)
    public AttendanceEvent? Event { get; set; }
    public DateTimeOffset? SeenAt { get; set; }        // kapan wajahnya pertama terlihat di sesi ini
    public DateTimeOffset DecidedAt { get; set; }
    public int? DecidedById { get; set; }              // dosen yang meng-override
    public uint Version { get; set; }                  // token konkurensi, diisi PostgreSQL (lihat AppDb)
}

// ------------------------------------------------------------------ wajah

// Pendaftaran wajah satu mahasiswa: tepat lima pose sebelum boleh diajukan.
public sealed class Enrollment
{
    public int Id { get; set; }
    public int StudentId { get; set; }
    public User? Student { get; set; }
    public required string Status { get; set; }        // EnrollmentStatus.*
    public required string Source { get; set; }        // EnrollmentSources.Web / Device
    public required string ModelSha256 { get; set; }   // model yang membuat embedding-nya
    public int? DeviceId { get; set; }                 // Edge yang mengirim (jalur Device)
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public int? DecidedById { get; set; }              // dosen wali yang menyetujui/menolak
    public string? Note { get; set; }                  // alasan penolakan
    public List<EnrollmentPose> Poses { get; set; } = [];
}

public sealed class EnrollmentPose
{
    public int Id { get; set; }
    public int EnrollmentId { get; set; }
    public Enrollment? Enrollment { get; set; }
    public required string Pose { get; set; }          // frontal, right, left, up, down
    public required byte[] Embedding { get; set; }     // 512 float32 little-endian = 2.048 byte
    public byte[]? CropPng { get; set; }               // crop 112x112, untuk diperiksa dosen wali
    public double FaceWidth { get; set; }              // lebar wajah di foto asli (piksel)
    public double? Yaw { get; set; }                   // arah wajah (lihat FaceQuality); null dari jalur Edge
    public double? Pitch { get; set; }
}

// Satu baris saja (Id = 1): versi galeri yang sedang berlaku.
public sealed class GalleryState
{
    public int Id { get; set; }
    public required string Version { get; set; }
    public DateTimeOffset PublishedAt { get; set; }
}
