namespace FaceAttendance.Domain;

// Aturan presensi murni: hanya angka dan waktu masuk, keputusan keluar. Tidak menyentuh database,
// jadi mudah diuji dan mudah dijelaskan di buku.
//
//   |<- Early ->|<----- Late ----->|
//   buka       mulai          batas tepat waktu              selesai
//   ----+-------+------------------+-----------------------------+---->
//       |  hadir (present)         |  terlambat (late)           |
//   sebelum "buka" dan sesudah "selesai": bukan bagian sesi ini.
public static class AttendanceRules
{
    public static DateTimeOffset OpensAt(Session session) => session.StartsAt.AddMinutes(-session.EarlyMinutes);

    public static bool IsInWindow(Session session, DateTimeOffset at) => at >= OpensAt(session) && at <= session.EndsAt;

    // null = waktu itu di luar jendela sesi.
    public static string? Decide(Session session, DateTimeOffset at)
    {
        if (!IsInWindow(session, at))
        {
            return null;
        }
        return at <= session.StartsAt.AddMinutes(session.LateMinutes) ? AttendanceStatus.Present : AttendanceStatus.Late;
    }

    // Jam dinding kampus (tanggal + "07:30") -> titik waktu UTC yang disimpan di database.
    public static DateTimeOffset ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo campus)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, campus.GetUtcOffset(local)).ToUniversalTime();
    }

    // Kebalikannya: titik waktu -> tanggal kampus (untuk mencari jadwal hari itu).
    public static DateOnly LocalDate(DateTimeOffset at, TimeZoneInfo campus) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, campus).DateTime);
}
