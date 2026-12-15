using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace FaceAttendance.Api.Features.Shared;

// Bagian "Campus" di appsettings.json, dibaca ke kelas bertipe (pola Options).
public sealed class CampusOptions
{
    public const string Section = "Campus";

    [Required] public string TimeZone { get; set; } = "";   // zona jam dinding jadwal kuliah ("Asia/Jakarta" = WIB)
    [Required] public string Term { get; set; } = "";       // semester berjalan, misalnya "2026-Ganjil"
}

// Pengaturan kampus yang sudah siap pakai: zona waktu sebagai objek, bukan teks.
public sealed class Campus(IOptions<CampusOptions> options)
{
    public TimeZoneInfo Zone { get; } = TimeZoneInfo.FindSystemTimeZoneById(options.Value.TimeZone);
    public string Term { get; } = options.Value.Term;

    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime);
}
