// Titik masuk backend = "composition root": satu-satunya tempat semua bagian dirakit.
//   1. Services (dependency injection) yang dipakai endpoint
//   2. Migrasi database saat mulai
//   3. Endpoint, dikelompokkan menurut SIAPA yang boleh memanggil (perangkat, admin, mahasiswa, dosen)
using System.Text.Json;
using System.Text.Json.Serialization;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// ---- 1. Services ----
builder.Services.AddOpenApi();                      // dokumen OpenAPI dari semua endpoint (tahap 01)
builder.Services.AddProblemDetails();               // semua jawaban galat berbentuk RFC 9457 (application/problem+json)
builder.Services.AddHealthChecks()
    .AddDbContextCheck<AppDb>();                    // /health juga memeriksa database bisa dihubungi

// Pengaturan dari appsettings.json dibaca ke kelas bertipe, lalu diperiksa SAAT SERVER MULAI:
// nilai yang salah membuat server menolak jalan, bukan gagal diam-diam
builder.Services.AddOptions<CampusOptions>()
    .BindConfiguration(CampusOptions.Section)
    .ValidateDataAnnotations()
    .Validate(o => TimeZoneInfo.TryFindSystemTimeZoneById(o.TimeZone, out _), "Campus:TimeZone tidak dikenal")
    .ValidateOnStart();
builder.Services.AddDbContext<AppDb>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Db")));
builder.Services.ConfigureHttpJsonOptions(options =>
{
    // Kontrak memakai snake_case (event_id, occurred_at), C# memakai PascalCase (EventId, OccurredAt).
    // Kebijakan ini menerjemahkan keduanya otomatis, ke dua arah.
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    // Properti bernilai null tidak ditulis sama sekali (Edge membaca "tidak ada" lebih aman daripada null).
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

var app = builder.Build();

// ---- 2. Migrasi: buat/ubah tabel sesuai kode, sebelum menerima request pertama ----
using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<AppDb>().Database.MigrateAsync();
}

// ---- 3. Pipeline dan endpoint ----
app.UseExceptionHandler();   // galat tak terduga -> 500 problem+json, tanpa membocorkan isi stack trace
app.UseStatusCodePages();    // jawaban galat tanpa badan (401 dari cookie, 404, 429) -> problem+json juga
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();                 // GET /openapi/v1.json
    app.MapScalarApiReference();      // GET /scalar
}
app.MapHealthChecks("/health");

app.Run();
