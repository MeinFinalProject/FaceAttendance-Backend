// Titik masuk backend. Tahap 01: kerangka, pemeriksaan kesehatan, dan dokumentasi API.
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();        // dokumen OpenAPI dibuat otomatis dari endpoint yang terdaftar
builder.Services.AddHealthChecks();   // /health: apakah server hidup (tahap 03 menambah cek database)

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();                 // GET /openapi/v1.json
    app.MapScalarApiReference();      // GET /scalar: halaman dokumentasi yang bisa dicoba dari browser
}
app.MapHealthChecks("/health");

app.Run();
