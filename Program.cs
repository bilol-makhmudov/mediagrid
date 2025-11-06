using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Minio;
using Minio.DataModel.Args;
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using SixLabors.ImageSharp;

var builder = WebApplication.CreateBuilder(args);

var minioOpts = builder.Configuration.GetSection("Minio").Get<MinioOptions>() ?? throw new InvalidOperationException("Minio section missing");
var connStr  = builder.Configuration.GetConnectionString("MasterMedia") ?? throw new InvalidOperationException("MasterMedia connection missing");

builder.Services.AddSingleton(minioOpts);
builder.Services.AddSingleton(_ => new MinioClient().WithEndpoint(minioOpts.Endpoint).WithCredentials(minioOpts.AccessKey, minioOpts.SecretKey).WithSSL(minioOpts.WithSSL).Build());
builder.Services.AddSingleton<IObjectStore, MinioObjectStore>();
builder.Services.AddSingleton<IImageProbe, ImageProbe>();
builder.Services.AddDbContextFactory<MasterMediaDbContext>(o => o.UseSqlServer(connStr));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddProblemDetails();
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 104_857_600);

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseSwagger();
app.UseSwaggerUI();

await using (var scope = app.Services.CreateAsyncScope())
{
    var mc = scope.ServiceProvider.GetRequiredService<IMinioClient>();
    if (!await mc.BucketExistsAsync(new BucketExistsArgs().WithBucket(minioOpts.Bucket)))
        await mc.MakeBucketAsync(new MakeBucketArgs().WithBucket(minioOpts.Bucket));

    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MasterMediaDbContext>>();
    await using var db = await factory.CreateDbContextAsync();
    await db.Database.MigrateAsync();
}

app.MapPost("/api/media", async Task<Results<Ok<UploadResult>, ProblemHttpResult>>([FromForm] MediaUploadForm form, IObjectStore store, IImageProbe probe, IDbContextFactory<MasterMediaDbContext> factory, CancellationToken cancellationToken) =>
{
    var file = form.File;
    if (file is null || file.Length == 0) 
        return TypedResults.Problem(statusCode: 400);

    var mime = file.ContentType?.ToLowerInvariant() ?? "application/octet-stream";
    if (!mime.StartsWith("image/")) 
        return TypedResults.Problem(statusCode: 415);

    await using var fileStream = file.OpenReadStream(); 
    using var memoryStream = new MemoryStream(); 
    await fileStream.CopyToAsync(memoryStream, cancellationToken);
    var bytes = memoryStream.ToArray();

    var hash = SHA256.HashData(bytes);
    var hashHex = Convert.ToHexString(hash).ToLowerInvariant();
    var ext = Path.GetExtension(file.FileName);
    var key = $"sha256/{hashHex[..2]}/{hashHex.Substring(2, 2)}/{hashHex}{ext}";

    if (!await store.ExistsAsync(key, cancellationToken)) 
        await store.PutAsync(key, bytes, mime, cancellationToken);

    var (w, h) = probe.GetSize(bytes);

    await using var dataContext = await factory.CreateDbContextAsync(cancellationToken);
    if (!await dataContext.Media.AnyAsync(x => x.Hash == hash, cancellationToken))
    {
        dataContext.Media.Add(new Media { Hash = hash, ObjectKey = key, MimeType = mime, SizeBytes = bytes.LongLength, Width = w, Height = h, CreatedAt = DateTime.UtcNow });
        await dataContext.SaveChangesAsync(cancellationToken);
    }

    var saved = await dataContext.Media.AsNoTracking().FirstAsync(x => x.Hash == hash, cancellationToken);

    return TypedResults.Ok( new UploadResult { 
            Id = saved.Id, 
            Hash = hashHex, 
            Key = key, 
            Mime = mime, 
            Size = bytes.LongLength, 
            Width = w, 
            Height = h });
})
.Accepts<MediaUploadForm>("multipart/form-data")
.Produces<UploadResult>(StatusCodes.Status200OK)
.ProducesProblem(StatusCodes.Status400BadRequest)
.ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
.DisableAntiforgery();

app.MapGet("/api/media/{id:long}/url", async Task<Results<Ok<UrlResult>, NotFound>>(
    long id,
    IDbContextFactory<MasterMediaDbContext> factory,
    IObjectStore store,
    MinioOptions mo,
    CancellationToken cancellationToken) =>
{
    await using var db = await factory.CreateDbContextAsync(cancellationToken);
    var m = await db.Media.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
    if (m is null) return TypedResults.NotFound();
    var url = await store.PresignGetAsync(m.ObjectKey, TimeSpan.FromMinutes(mo.PresignMinutes), cancellationToken);
    return TypedResults.Ok(new UrlResult { Url = url });
});

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.Run();


public class MinioOptions
{
    public string Endpoint { get; set; } = default!;
    public string AccessKey { get; set; } = default!;
    public string SecretKey { get; set; } = default!;
    public string Bucket { get; set; } = "media";
    public bool WithSSL { get; set; } = false;
    public int PresignMinutes { get; set; } = 15;
}

public class MediaUploadForm
{
    public IFormFile File { get; set; } = default!;
}

public class UploadResult
{
    public long Id { get; set; }
    public string Hash { get; set; } = default!;
    public string Key { get; set; } = default!;
    public string Mime { get; set; } = default!;
    public long Size { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
}

public class UrlResult { 
    public string Url { get; set; } = default!; 
}

public class Media
{
    [Key] public long Id { get; set; }
    [Required] public byte[] Hash { get; set; } = [];
    [Required, MaxLength(512)] public string ObjectKey { get; set; } = "";
    [Required, MaxLength(100)] public string MimeType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class MasterMediaDbContext : DbContext
{
    public DbSet<Media> Media => Set<Media>();
    public MasterMediaDbContext(DbContextOptions<MasterMediaDbContext> options) : base(options) { }
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Media>().Property(x => x.Hash).HasColumnType("varbinary(32)");
        b.Entity<Media>().HasIndex(x => x.Hash).IsUnique();
    }
}

public interface IObjectStore
{
    Task<bool> ExistsAsync(string key, CancellationToken ct);
    Task PutAsync(string key, byte[] bytes, string mime, CancellationToken ct);
    Task<string> PresignGetAsync(string key, TimeSpan ttl, CancellationToken ct);
}

public class MinioObjectStore : IObjectStore
{
    private readonly IMinioClient _c; private readonly MinioOptions _o;
    public MinioObjectStore(IMinioClient c, MinioOptions o) { _c = c; _o = o; }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        try { await _c.StatObjectAsync(new StatObjectArgs().WithBucket(_o.Bucket).WithObject(key), ct); return true; }
        catch (Minio.Exceptions.ObjectNotFoundException) { return false; }
    }

    public async Task PutAsync(string key, byte[] bytes, string mime, CancellationToken ct)
    {
        using var ms = new MemoryStream(bytes);
        var args = new PutObjectArgs().WithBucket(_o.Bucket).WithObject(key).WithStreamData(ms).WithObjectSize(bytes.LongLength).WithContentType(mime);
        await _c.PutObjectAsync(args, ct);
    }

    public Task<string> PresignGetAsync(string key, TimeSpan ttl, CancellationToken ct) =>
        _c.PresignedGetObjectAsync(new PresignedGetObjectArgs().WithBucket(_o.Bucket).WithObject(key).WithExpiry((int)ttl.TotalSeconds));
}

public interface IImageProbe { 
    (int? w, int? h)  GetSize(byte[] bytes);
}

public class ImageProbe : IImageProbe
{
    public (int? w, int? h) GetSize(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var info = Image.Identify(ms);
            return info is null ? (null, null) : (info.Width, info.Height);
        }
        catch { return (null, null); }
    }
}
