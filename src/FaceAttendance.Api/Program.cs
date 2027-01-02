// Titik masuk backend = "composition root": satu-satunya tempat semua bagian dirakit.
//   1. Service (dependency injection): database, JSON, login, SignalR, model wajah, service fitur
//   2. Migrasi database saat mulai
//   3. Endpoint, dikelompokkan menurut SIAPA yang boleh memanggil (perangkat, admin, mahasiswa, dosen)
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using FaceAttendance.Api.Features.Admin;
using FaceAttendance.Api.Features.Attendance;
using FaceAttendance.Api.Features.Auth;
using FaceAttendance.Api.Features.Dashboard;
using FaceAttendance.Api.Features.Devices;
using FaceAttendance.Api.Features.Enrollments;
using FaceAttendance.Api.Features.Gallery;
using FaceAttendance.Api.Features.Krs;
using FaceAttendance.Api.Features.Sessions;
using FaceAttendance.Api.Features.Shared;
using FaceAttendance.Domain;
using FaceAttendance.Infrastructure.Face;
using FaceAttendance.Infrastructure.Persistence;
using FaceAttendance.Infrastructure.Realtime;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// ---- 1. Service ----
builder.Services.AddOpenApi();                      // dokumen OpenAPI dari semua endpoint (tahap 01)
builder.Services.AddProblemDetails();               // semua jawaban galat berbentuk RFC 9457 (application/problem+json)
builder.Services.AddHealthChecks()
    .AddDbContextCheck<AppDb>();                    // /health juga memeriksa database bisa dihubungi

// Pengaturan dari appsettings.json dibaca ke kelas bertipe, lalu diperiksa SAAT SERVER MULAI:
// nilai yang salah membuat server menolak jalan, bukan gagal diam-diam di tengah kuliah.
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

// Login portal: cookie sesi. API menjawab 401/403, bukan mengalihkan ke halaman login (itu urusan frontend).
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "face_attendance_session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax; // situs lain tidak bisa "menumpang" cookie lewat form POST
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(Roles.Student, policy => policy.RequireRole(Roles.Student))
    .AddPolicy(Roles.Lecturer, policy => policy.RequireRole(Roles.Lecturer));

// Batasi percobaan login: 20 per menit per alamat IP (menahan tebak-tebakan password).
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(AuthEndpoints.LoginLimit, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
});

// SignalR untuk notifikasi langsung ke portal; isi pesannya juga snake_case.
builder.Services.AddSignalR().AddJsonProtocol(options =>
    options.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

builder.Services.AddOptions<AdminOptions>().BindConfiguration(AdminOptions.Section); // kosong = admin mati
builder.Services.AddOptions<FaceOptions>()
    .BindConfiguration(FaceOptions.Section)
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddSingleton<Campus>();            // zona waktu + semester berjalan
builder.Services.AddSingleton<DeviceChannels>();    // satu daftar kanal Edge untuk seluruh aplikasi
builder.Services.AddSingleton<FaceExtractor>();     // model ONNX dimuat sekali, dipakai bersama
builder.Services.AddSingleton<PortalNotifier>();
builder.Services.AddHybridCache(options =>          // cache galeri: memori proses ini (lihat GalleryPublisher)
    options.MaximumPayloadBytes = GalleryPublisher.MaxCachedBytes);
builder.Services.AddScoped<GalleryPublisher>();     // satu per request (memakai AppDb yang juga per request)
builder.Services.AddScoped<SessionService>();
builder.Services.AddScoped<AttendanceService>();
builder.Services.AddHostedService<SessionGenerator>();

var app = builder.Build();

// ---- 2. Migrasi: buat/ubah tabel sesuai kode, sebelum menerima request pertama ----
using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<AppDb>().Database.MigrateAsync();
}
_ = app.Services.GetRequiredService<FaceExtractor>(); // muat model sekarang, bukan saat wizard pertama dipakai

// ---- 3. Pipeline dan endpoint ----
app.UseExceptionHandler();   // galat tak terduga -> 500 problem+json, tanpa membocorkan isi stack trace
app.UseStatusCodePages();    // jawaban galat tanpa badan (401 dari cookie, 404, 429) -> problem+json juga
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();                 // GET /openapi/v1.json
    app.MapScalarApiReference();      // GET /scalar
}
app.UseWebSockets();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapHealthChecks("/health");

// Edge: semua butuh token perangkat (DeviceAuthFilter).
var device = app.MapGroup("/api/device").AddEndpointFilter<DeviceAuthFilter>().WithTags("Edge");
device.MapAttendanceIngest();     // POST /api/device/attendance-events
device.MapGalleryDownload();      // GET  /api/device/gallery
device.MapDeviceEnrollment();     // POST /api/device/enrollments
device.MapDeviceChannel();        // GET  /api/device/channel (WebSocket)

// Admin (pengisian data induk dan tes integrasi): butuh X-Admin-Key.
var admin = app.MapGroup("/api/admin").AddEndpointFilter<AdminKeyFilter>().WithTags("Admin");
admin.MapMasterData();
admin.MapDeviceAdmin();
admin.MapEnrollmentAdmin();
admin.MapAttendanceAdmin();

// Portal: login dengan cookie.
app.MapGroup("/api/auth").WithTags("Auth").MapAuth();
app.MapGroup("/api/rooms").RequireAuthorization().WithTags("Ruang").MapRooms();
app.MapHub<PortalHub>("/hubs/portal");

var student = app.MapGroup("/api/student").RequireAuthorization(Roles.Student).WithTags("Mahasiswa");
student.MapStudentDashboard();
student.MapStudentAttendance();
student.MapStudentKrs();
student.MapFaceWizard();

var lecturer = app.MapGroup("/api/lecturer").RequireAuthorization(Roles.Lecturer).WithTags("Dosen");
lecturer.MapLecturerDashboard();
lecturer.MapLecturerSessions();
lecturer.MapLecturerAttendance();

// Dosen wali = dosen; setiap endpoint memeriksa sendiri bahwa mahasiswanya memang mahasiswa walinya.
var advisor = app.MapGroup("/api/advisor").RequireAuthorization(Roles.Lecturer).WithTags("Dosen wali");
advisor.MapAdvisorStudents();
advisor.MapAdvisorKrs();
advisor.MapAdvisorEnrollments();

app.Run();
