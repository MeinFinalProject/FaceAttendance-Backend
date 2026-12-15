using FaceAttendance.Domain;

namespace FaceAttendance.Domain.Tests;

// Aturan hadir/terlambat diuji di titik-titik batasnya: tepat sebelum, tepat pada, dan tepat sesudah.
// Kesalahan "kurang satu" (< lawan <=) paling sering bersembunyi di batas seperti ini.
public class AttendanceRulesTests
{
    // Kuliah 07:30-09:10 WIB (00:30-02:10 UTC), pintu dibuka 15 menit lebih awal, terlambat setelah 15 menit.
    private static readonly Session Lecture = new()
    {
        Kind = SessionKinds.Regular,
        StartsAt = new DateTimeOffset(2026, 12, 14, 0, 30, 0, TimeSpan.Zero),
        EndsAt = new DateTimeOffset(2026, 12, 14, 2, 10, 0, TimeSpan.Zero),
        EarlyMinutes = 15,
        LateMinutes = 15,
    };

    [Theory]
    [InlineData(-16, null)]                      // sebelum dibuka: bukan bagian sesi ini
    [InlineData(-15, AttendanceStatus.Present)]  // tepat saat dibuka
    [InlineData(0, AttendanceStatus.Present)]    // tepat saat mulai
    [InlineData(15, AttendanceStatus.Present)]   // batas terakhir tepat waktu
    [InlineData(16, AttendanceStatus.Late)]
    [InlineData(100, AttendanceStatus.Late)]     // tepat saat selesai
    [InlineData(101, null)]                      // sesudah selesai
    public void Decide_FollowsSessionWindow(int minutesFromStart, string? expected)
    {
        var at = Lecture.StartsAt.AddMinutes(minutesFromStart);

        Assert.Equal(expected, AttendanceRules.Decide(Lecture, at));
    }

    [Fact]
    public void ToUtc_ConvertsCampusWallClock()
    {
        var jakarta = TimeZoneInfo.FindSystemTimeZoneById("Asia/Jakarta");

        var utc = AttendanceRules.ToUtc(new DateOnly(2026, 12, 14), new TimeOnly(7, 30), jakarta);

        Assert.Equal(new DateTimeOffset(2026, 12, 14, 0, 30, 0, TimeSpan.Zero), utc);
    }

    [Fact]
    public void LocalDate_UsesCampusDateNotUtcDate()
    {
        var jakarta = TimeZoneInfo.FindSystemTimeZoneById("Asia/Jakarta");

        // 17:30 UTC tanggal 13 = 00:30 WIB tanggal 14.
        var date = AttendanceRules.LocalDate(new DateTimeOffset(2026, 12, 13, 17, 30, 0, TimeSpan.Zero), jakarta);

        Assert.Equal(new DateOnly(2026, 12, 14), date);
    }
}
