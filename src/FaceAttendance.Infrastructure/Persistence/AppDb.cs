using FaceAttendance.Domain;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendance.Infrastructure.Persistence;

// DbContext = "sesi" ke database: tempat menanyakan data (LINQ) dan menyimpan perubahan
// (SaveChangesAsync). Satu objek per request HTTP (didaftarkan sebagai scoped di Program.cs).
public sealed class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Room> Rooms => Set<Room>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<Class> Classes => Set<Class>();
    public DbSet<Schedule> Schedules => Set<Schedule>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<KrsPlan> KrsPlans => Set<KrsPlan>();
    public DbSet<KrsItem> KrsItems => Set<KrsItem>();
    public DbSet<AttendanceEvent> AttendanceEvents => Set<AttendanceEvent>();
    public DbSet<AttendanceRecord> AttendanceRecords => Set<AttendanceRecord>();
    public DbSet<Enrollment> Enrollments => Set<Enrollment>();
    public DbSet<EnrollmentPose> EnrollmentPoses => Set<EnrollmentPose>();
    public DbSet<GalleryState> GalleryStates => Set<GalleryState>();

    // Aturan yang tidak bisa ditebak dari nama properti: indeks unik, tipe kolom khusus.
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>().HasIndex(u => u.Username).IsUnique();
        model.Entity<Room>().HasIndex(r => r.Code).IsUnique();

        model.Entity<Device>().HasIndex(d => d.TokenHash).IsUnique();
        model.Entity<Device>().Property(d => d.LastStatus).HasColumnType("jsonb");

        // Satu sesi reguler per jadwal per tanggal. Sesi tambahan (ScheduleId null) tidak terkena:
        // PostgreSQL menganggap dua NULL tidak sama.
        model.Entity<Session>().HasIndex(s => new { s.ScheduleId, s.LocalDate }).IsUnique();
        model.Entity<Session>().HasIndex(s => new { s.RoomId, s.StartsAt });

        model.Entity<KrsPlan>().HasIndex(p => new { p.StudentId, p.Term }).IsUnique();
        model.Entity<KrsItem>().HasIndex(i => new { i.PlanId, i.ClassId }).IsUnique();

        // Indeks unik event_id = jaminan "tepat satu kali" di level database:
        // kiriman ulang catatan yang sama tidak akan pernah menjadi dua baris.
        model.Entity<AttendanceEvent>().HasIndex(e => e.EventId).IsUnique();
        model.Entity<AttendanceEvent>().HasIndex(e => new { e.RoomId, e.OccurredAt });
        model.Entity<AttendanceEvent>().HasIndex(e => e.SessionId);
        // Urutan daftar catatan admin (terbaru dulu). Pagination kursor membaca indeks ini mulai dari
        // posisi kursor, jadi halaman ke-100 secepat halaman pertama.
        model.Entity<AttendanceEvent>().HasIndex(e => new { e.OccurredAt, e.Id });

        model.Entity<AttendanceRecord>().HasIndex(a => new { a.SessionId, a.StudentId }).IsUnique();
        // Version = kolom sistem xmin PostgreSQL: nomor transaksi terakhir yang mengubah baris itu. Setiap
        // UPDATE/DELETE baris ini dari EF ditambah syarat "AND xmin = <versi saat dibaca>". Bila orang lain
        // sudah mengubahnya, tidak ada baris yang cocok dan EF melempar DbUpdateConcurrencyException.
        model.Entity<AttendanceRecord>().Property(a => a.Version).IsRowVersion();

        model.Entity<Enrollment>().HasIndex(e => new { e.StudentId, e.Status });
        // Paling banyak satu pengajuan yang menunggu dan satu yang disetujui per mahasiswa, walau dua permintaan
        // datang bersamaan. Status lain (superseded, rejected) tidak terkena filter, jadi boleh berapa pun.
        model.Entity<Enrollment>().HasIndex(e => new { e.StudentId, e.Status }, "IX_Enrollments_OneActivePerStudent")
            .IsUnique()
            .HasFilter($"\"Status\" IN ('{EnrollmentStatus.Submitted}', '{EnrollmentStatus.Approved}')");
        model.Entity<EnrollmentPose>().HasIndex(p => new { p.EnrollmentId, p.Pose }).IsUnique();

        model.Entity<GalleryState>().Property(g => g.Id).ValueGeneratedNever(); // Id selalu 1, bukan auto
    }
}
