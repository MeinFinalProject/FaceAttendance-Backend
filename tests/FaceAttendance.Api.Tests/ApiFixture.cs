using FaceAttendance.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace FaceAttendance.Api.Tests;

// Disiapkan SEKALI untuk semua kelas tes bertanda [Collection(ApiCollection.Name)], lalu dibuang:
//   1. container PostgreSQL 18 baru yang kosong (bukan database pengembanganmu)
//   2. backend lengkap (Program.cs) yang berjalan di dalam proses tes dan tersambung ke container itu
// Setiap tes membuat datanya sendiri dengan nama acak, jadi berbagi satu database tidak saling mengganggu.
public sealed class ApiFixture : IAsyncLifetime
{
    public const string AdminKey = "test-admin-key";

    private readonly PostgreSqlContainer _database = new PostgreSqlBuilder("postgres:18").Build();

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await _database.StartAsync();
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            // "Testing": appsettings.Development.json (database Docker di laptopmu) tidak ikut dibaca.
            web.UseEnvironment("Testing");
            web.UseSetting("ConnectionStrings:Db", _database.GetConnectionString());
            web.UseSetting("Admin:ApiKey", AdminKey);
        });
    }

    // Backend kedua di database yang sama, tetapi setiap SaveChanges yang menambah baris TEntity gagal.
    // Dipakai untuk membuktikan bahwa pekerjaan yang gagal di tengah tidak meninggalkan perubahan setengah jadi.
    public WebApplicationFactory<Program> FailingOnInsertOf<TEntity>() where TEntity : class =>
        Factory.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppDb>(options => options.AddInterceptors(new InsertFailure<TEntity>()))));

    private sealed class InsertFailure<TEntity> : SaveChangesInterceptor where TEntity : class
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var inserting = eventData.Context!.ChangeTracker.Entries<TEntity>().Any(e => e.State == EntityState.Added);
            return inserting
                ? throw new InvalidOperationException("Kegagalan buatan dari tes")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _database.DisposeAsync();
    }
}

// "Koleksi" = kelompok kelas tes yang berbagi satu fixture. Tanpa ini, setiap kelas tes menyalakan
// container PostgreSQL sendiri (lambat). Tes dalam satu koleksi dijalankan bergantian, tidak paralel.
[CollectionDefinition(Name)]
public class ApiCollection : ICollectionFixture<ApiFixture>
{
    public const string Name = "api";
}
