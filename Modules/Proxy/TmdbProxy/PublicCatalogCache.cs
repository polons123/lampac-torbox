using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Shared;

namespace LampyrisCaching;

// Фильтр выполняется внутри MVC после авторизации. Ключи содержат только параметры публичного представления.
internal sealed class PublicCatalogCacheAttribute : Attribute, IAsyncResourceFilter
{
    private static readonly Store Images = new("tmdb/images", 1024);
    private static readonly Store Tmdb = new("catalog/tmdb", 48);
    private static readonly Store Cub = new("catalog/cub", 16);
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1)).ToArray();
    private const int ImageDays = 30;
    private static readonly SemaphoreSlim CaptureSlots = new(8);
    private static readonly string[] Conditional = { "Range", "If-Range", "If-Match", "If-None-Match", "If-Modified-Since", "If-Unmodified-Since", "Cache-Control", "Pragma" };
    private static (Store store, string key, int minutes) Policy(HttpRequest request)
    {
        if (request.Method != "GET" || Conditional.Any(request.Headers.ContainsKey)) return default;
        string path = request.Path.Value ?? "";
        bool image = Regex.IsMatch(path, @"^/tmdb/img/t/p/(?:w[0-9]+|h[0-9]+|original)/[A-Za-z0-9_-]+\.(?:jpg|jpeg|png|webp|avif)$");
        bool cub = path.StartsWith("/lampyris/cub", StringComparison.Ordinal);
        int minutes;
        if (image) minutes = ImageDays * 1440;
        else if (Regex.IsMatch(path, @"^/tmdb/api/3/(?:movie|tv|person)/[0-9]+(?:/(?:credits|images|external_ids|translations|release_dates|videos|season/[0-9]+))?$")) minutes = 1440;
        else if (Regex.IsMatch(path, @"^/(?:tmdb/api/3/collection/[0-9]+|lampyris/cub/collections/[0-9]+|lampyris/cub-collections)$")) minutes = 60;
        else if (Regex.IsMatch(path, @"^/(?:tmdb/api/3/(?:trending/(?:all|movie|tv)/(?:day|week)|(?:movie|tv)/(?:popular|now_playing|top_rated|on_the_air))|lampyris/cub(?:/?|/top/(?:fire|hundred)/(?:movie|tv)))$")) minutes = 10;
        else return default;

        var key = new StringBuilder("v2|").Append(path);
        foreach (var pair in request.Query.OrderBy(q => q.Key, StringComparer.Ordinal))
        {
            // Именно эти параметры контроллер исключает из обращения к TMDB.
            if (CoreInit.SkipQueryKeys.Contains(pair.Key)) continue;
            if (!image && !cub && pair.Key.Equals("api_key", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(CoreInit.conf.cub?.api_key)) return default;
                continue;
            }
            if (image || pair.Value.Count != 1 || string.IsNullOrEmpty(pair.Value[0]) || pair.Value[0].Length > 120 ||
                !Regex.IsMatch(pair.Key, "^(?:page|language|include_image_language|append_to_response|region|sort|category)$")) return default;
            if (pair.Key == "append_to_response" && pair.Value[0].Split(',').Any(x => !Regex.IsMatch(x, "^(credits|images|external_ids|videos|translations|release_dates|content_ratings)$"))) return default;
            key.Append('&').Append(pair.Key).Append('=').Append(Uri.EscapeDataString(pair.Value[0]));
        }
        return (image ? Images : cub ? Cub : Tmdb, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString()))), minutes);
    }

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var (store, key, minutes) = Policy(http.Request);
        if (store == null) { await next(); return; }
        var gate = Gates[Convert.ToByte(key.Substring(0, 2), 16)];
        await gate.WaitAsync(http.RequestAborted);
        try
        {
            var hit = store.Read(key);
            if (hit != null)
            {
                http.Response.Headers["X-Lampac-Cache"] = "HIT";
                http.Response.StatusCode = hit.Status;
                context.Result = new FileContentResult(hit.Bytes, hit.Type);
                return;
            }
            http.Response.Headers["X-Lampac-Cache"] = "MISS";
            if (!CaptureSlots.Wait(0)) { await next(); return; }
            try
            {
                var response = http.Response;
                var original = response.Body;
                bool image = store == Images;
                using var capture = new Capture(original, image ? 8 << 20 : 2 << 20);
                response.Body = capture;
                try
                {
                    var result = await next();
                    if (result.Exception != null && !result.ExceptionHandled) return;
                    await response.BodyWriter.FlushAsync(http.RequestAborted);
                }
                finally { response.Body = original; }

                int status = response.StatusCode;
                string type = response.ContentType ?? "application/octet-stream";
                if (status != 200 && !(image && status == 404)) return;
                // Остальные представления должны соблюдать семантику управляющих заголовков контроллера.
                var headers = response.Headers;
                if (headers.ContainsKey("Set-Cookie") || headers.ContainsKey("Cache-Control") ||
                    headers.ContainsKey("ETag") || headers.ContainsKey("Last-Modified") || headers.ContainsKey("Expires") ||
                    headers.ContainsKey("Content-Disposition") || headers.ContainsKey("Content-Range") ||
                    headers["Vary"].ToString().Split(',').Any(value => value.Trim().Length != 0 &&
                        !value.Trim().Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))) return;
                byte[] bytes = capture.Bytes();
                if (bytes == null || (response.ContentLength.HasValue && response.ContentLength.Value != bytes.Length)) return;
                if (status == 404 || Valid(bytes, type, image))
                    store.Write(key, new Entry(status, type, bytes), status == 404 ? 5 : minutes, image && status == 200);
            }
            finally { CaptureSlots.Release(); }
        }
        finally { gate.Release(); }
    }

    // Исходный ответ передаётся сразу. Для больших объектов сохраняется только обычная выдача.
    private sealed class Capture(Stream destination, int limit) : Stream
    {
        private MemoryStream copy = new();
        private void Observe(ReadOnlySpan<byte> bytes)
        {
            if (copy == null) return;
            if (copy.Length + bytes.Length <= limit) copy.Write(bytes);
            else { copy.Dispose(); copy = null; }
        }
        public byte[] Bytes() => copy?.ToArray();
        public override void Write(byte[] data, int offset, int count)
        {
            destination.Write(data, offset, count);
            Observe(data.AsSpan(offset, count));
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            await destination.WriteAsync(data, token);
            Observe(data.Span);
        }
        public override Task WriteAsync(byte[] data, int offset, int count, CancellationToken token) =>
            WriteAsync(data.AsMemory(offset, count), token).AsTask();
        public override void Flush() => destination.Flush();
        public override Task FlushAsync(CancellationToken token) => destination.FlushAsync(token);
        protected override void Dispose(bool disposing) { if (disposing) copy?.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] data, int offset, int count) => throw new NotSupportedException();
    }

    private static bool Valid(byte[] bytes, string type, bool image)
    {
        if (image)
        {
            if (!type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || bytes.Length < 12) return false;
            return (bytes[0] == 255 && bytes[1] == 216 && bytes[^2] == 255 && bytes[^1] == 217)
                || bytes.AsSpan(0,8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10})
                || (Encoding.ASCII.GetString(bytes,0,4) == "RIFF" && Encoding.ASCII.GetString(bytes,8,4) == "WEBP")
                || Encoding.ASCII.GetString(bytes,4,8) == "ftypavif";
        }
        if (!type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)) return false;
        try { using var doc = JsonDocument.Parse(bytes); return doc.RootElement.ValueKind == JsonValueKind.Object && !doc.RootElement.TryGetProperty("accsdb", out _); }
        catch (JsonException) { return false; }
    }

    private sealed record Entry(int Status, string Type, byte[] Bytes);

    private sealed class Store
    {
        private readonly string directory;
        private readonly long limit;
        private readonly object sync = new();
        private long used = -1;
        private long nextSweep;
        public Store(string name, int mib) { directory = Path.Combine("/var/cache/lampac", name); limit = (long)mib << 20; }
        private static long Cost(long n) => Math.Max(4096, ((n + 4095) / 4096) * 4096);
        private static bool DiskError(Exception e) => e is IOException || e is UnauthorizedAccessException;
        private void Remove(FileInfo file) { long cost = Cost(file.Length); file.Delete(); if (used >= 0) used -= cost; }
        // Первое обращение после суточного интервала ставит уборку в фон.
        private void Schedule()
        {
            long now = DateTime.UtcNow.Ticks;
            long previous = Interlocked.Read(ref nextSweep);
            if (now < previous || Interlocked.CompareExchange(ref nextSweep, now + TimeSpan.TicksPerDay, previous) != previous) return;
            _ = Task.Run(() => { lock (sync) { try { Sweep(); } catch (Exception e) when (DiskError(e)) { used = -1; } } });
        }
        private void Sweep()
        {
            Directory.CreateDirectory(directory);
            foreach (var staging in new DirectoryInfo(directory).EnumerateFiles("*.cache.tmp"))
                if (staging.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)) staging.Delete();
            used = 0;
            foreach (var f in new DirectoryInfo(directory).EnumerateFiles("*.cache"))
            {
                try
                {
                    using var reader = new BinaryReader(f.OpenRead());
                    long expires = reader.ReadInt64();
                    if ((expires == 0 ? f.LastWriteTimeUtc.AddDays(ImageDays).Ticks : expires) <= DateTime.UtcNow.Ticks) f.Delete();
                    else used += Cost(f.Length);
                }
                catch (EndOfStreamException) { f.Delete(); }
            }
        }
        public Entry Read(string key)
        {
            Schedule();
            var f = new FileInfo(Path.Combine(directory, key + ".cache"));
            try
            {
                if (!f.Exists) return null;
                using var reader = new BinaryReader(new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                long expires = reader.ReadInt64();
                var now = DateTime.UtcNow;
                if ((expires == 0 ? f.LastWriteTimeUtc.AddDays(ImageDays).Ticks : expires) <= now.Ticks) return null;
                if (reader.BaseStream.Length > 8388864) return null;
                int status = reader.ReadInt32(); string type = reader.ReadString(); int n = reader.ReadInt32();
                if (n < 0 || n > 8388608 || n != reader.BaseStream.Length - reader.BaseStream.Position) return null;
                var bytes = reader.ReadBytes(n);
                if (bytes.Length != n) return null;
                if (now - f.LastWriteTimeUtc > TimeSpan.FromMinutes(1)) f.LastWriteTimeUtc = now;
                return new Entry(status, type, bytes);
            }
            catch (Exception e) when (DiskError(e)) { return null; }
        }
        public void Write(string key, Entry entry, int minutes, bool sliding)
        {
            lock (sync)
            {
                string file = Path.Combine(directory, key + ".cache");
                string staging = file + ".tmp";
                try
                {
                    if (used < 0) Sweep();
                    long estimate = Cost(entry.Bytes.Length + 256);
                    if (new DriveInfo(directory).AvailableFreeSpace < (2L << 30) + estimate) return;
                    if (used + estimate > limit)
                        foreach (var old in new DirectoryInfo(directory).EnumerateFiles("*.cache").OrderBy(x => x.LastWriteTimeUtc))
                        { Remove(old); if (used + estimate <= limit * 4 / 5) break; }
                    using (var writer = new BinaryWriter(File.Create(staging)))
                    {
                        writer.Write(sliding ? 0L : DateTime.UtcNow.AddMinutes(minutes).Ticks);
                        writer.Write(entry.Status); writer.Write(entry.Type); writer.Write(entry.Bytes.Length); writer.Write(entry.Bytes);
                    }
                    var oldFile = new FileInfo(file);
                    long previous = oldFile.Exists ? Cost(oldFile.Length) : 0;
                    File.Move(staging, file, true);
                    used += Cost(new FileInfo(file).Length) - previous;
                }
                catch (Exception e) when (DiskError(e)) { used = -1; }
                finally { try { File.Delete(staging); } catch (Exception e) when (DiskError(e)) { } }
            }
        }
    }
}
