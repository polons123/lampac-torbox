using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;

namespace TorBox;

public partial class TorBoxController
{
    const string infuseLibrarySelection = "infuse-library";
    const string infuseLibraryPrefix = "infuse-";

    public sealed class InfuseLibraryInput
    {
        public long? id { get; set; }
        public InfuseLibraryFile[] files { get; set; }
    }

    public sealed class InfuseLibraryFile
    {
        public long? id { get; set; }
        public string filename { get; set; }
    }

    [HttpPost, Route("torbox/infuse/library"), RequestSizeLimit(524288)]
    public Task<ActionResult> CreateInfuseLibrary([FromBody] InfuseLibraryInput input) => Guard(async (_, key) =>
    {
        if (!externalPlaylistsAllowed || !serverCredentials)
            return Error(403, "Внешние плейлисты TorBox требуют разрешения администратора и серверного ключа.");
        if (input?.id == null || input.id < 0 || input.files is not { Length: >= 1 and <= 256 }
            || input.files.Any(file => file?.id == null || file.id < 0 || !InfuseLibraryFilename(file.filename))
            || input.files.Select(file => file.id).Distinct().Count() != input.files.Length)
            return Error(400, "Некорректный список видеофайлов Infuse.");

        long torrentId = input.id.Value;
        var torrent = Rows(await Call($"mylist?id={torrentId}&bypass_cache=true&files=true", key))
            .FirstOrDefault(row => (long?)row["id"] == torrentId);
        if (torrent == null)
            return Error(404, "Раздача отсутствует в TorBox.");
        bool ready = torrent["download_present"]?.Type == JTokenType.Boolean
            ? (bool)torrent["download_present"]
            : (bool?)torrent["download_finished"] == true;
        if (!ready)
            return Error(409, "Раздача ещё не готова в TorBox.");

        var videoIds = (torrent["files"] as JArray ?? new JArray()).Where(InfuseVideo)
            .Select(file => (long?)file["id"]).ToHashSet();
        if (input.files.Any(file => !videoIds.Contains(file.id)))
            return Error(400, "Выберите видеофайлы этой раздачи.");

        string uid = requestInfo.user_uid;
        string keyHash = SeriesKeyHash(key);
        var episodes = input.files.Select(file => new SeriesEpisode {
            Pick = new Pick { Id = torrentId },
            File = file.id.Value,
            Name = file.filename
        }).ToList();

        string access;
        lock (externalGate)
        {
            LoadExternal();
            var existing = externalPlaylists.Values.FirstOrDefault(playlist =>
                playlist.Ready && !playlist.Revoked && playlist.Uid == uid
                && playlist.State?.Selection == infuseLibrarySelection && playlist.State.KeyHash == keyHash
                && playlist.State.Episodes.Select(episode => (episode.Pick.Id, episode.File, episode.Name))
                    .SequenceEqual(episodes.Select(episode => (episode.Pick.Id, episode.File, episode.Name))));
            if (existing != null)
                return Payload(new { success = true, access = InfuseLibraryAccess(key, existing.State.Owner) });

            var playlist = new ExternalPlaylist {
                Uid = uid,
                ServerMode = true,
                Ready = true,
                State = new SeriesSession {
                    // Соль остаётся на диске. По ней без серверного ключа нельзя восстановить ссылку.
                    Owner = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                    Selection = infuseLibrarySelection,
                    KeyHash = keyHash,
                    Episodes = episodes
                }
            };
            access = InfuseLibraryAccess(key, playlist.State.Owner);
            string hash = ExternalHash(access);
            var snapshot = ExternalSnapshot();
            snapshot[hash] = StoredExternal(playlist);
            WriteExternal(snapshot);
            externalPlaylists[hash] = playlist;
        }
        return Payload(new { success = true, access });
    });

    [AllowAnonymous]
    [AcceptVerbs("GET", "HEAD", Route = "torbox/series/external/{access}/library/{index:int}/{filename}")]
    public async Task<ActionResult> ReadInfuseLibrary(string access, int index, string filename)
    {
        Response.Headers["Cache-Control"] = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        if (access == null || !Regex.IsMatch(access, @"^infuse-[a-f0-9]{64}\z"))
            return NotFound();

        try
        {
            ExternalPlaylist playlist;
            lock (externalGate)
            {
                LoadExternal();
                if (!externalPlaylists.TryGetValue(ExternalHash(access), out playlist)
                    || playlist.Revoked || !playlist.Ready || playlist.State?.Selection != infuseLibrarySelection)
                    return Error(410, "Плейлист Infuse отозван или отсутствует.");
            }
            if (index < 0 || index >= playlist.State.Episodes.Count)
                return NotFound();
            var episode = playlist.State.Episodes[index];
            if (!string.Equals(episode.Name, filename, StringComparison.Ordinal))
                return NotFound();

            var config = Config("file");
            if (!externalPlaylistsAllowed || !serverCredentials || (config["allowed_uids"] as JArray)?.Any(uid =>
                string.Equals((string)uid, playlist.Uid, StringComparison.OrdinalIgnoreCase)) != true)
                return Error(403, "Нет доступа к этому плейлисту Infuse.");
            string key = ((string)config["api_key"] ?? "").Trim();
            if (key.Length == 0 || SeriesKeyHash(key) != playlist.State.KeyHash)
                return Error(410, "Ключ TorBox изменился. Сохраните плейлист заново.");

            if (!await playlist.State.Gate.WaitAsync(TimeSpan.FromSeconds(10), HttpContext.RequestAborted))
                return Error(429, "TorBox ещё готовит ссылку. Повторите запрос.");
            Uri cdn;
            try
            {
                if (playlist.Revoked)
                    return Error(410, "Плейлист Infuse отозван.");
                string path = $"requestdl?token={Uri.EscapeDataString(key)}&torrent_id={episode.Pick.Id.Value}&file_id={episode.File}&redirect=false";
                string url = (string)await Call(path, key);
                if (!Uri.TryCreate(url, UriKind.Absolute, out cdn) || cdn.Scheme != Uri.UriSchemeHttps
                    || cdn.Port != 443 || cdn.UserInfo.Length != 0
                    || !cdn.IdnHost.EndsWith(".tb-cdn.st", StringComparison.OrdinalIgnoreCase))
                    return Error(502, "TorBox не вернул ссылку на файл.");
            }
            finally
            {
                playlist.State.Gate.Release();
            }
            return await RelayInfuseLibrary(playlist, cdn);
        }
        catch (TorBoxException error) { return TorBoxError(error); }
        catch (HttpRequestException) { return InfuseLibraryStreamError(502, "Не удалось связаться с TorBox."); }
        catch (IOException) { return InfuseLibraryStreamError(502, "Соединение с TorBox прервалось."); }
        catch (OperationCanceledException) { return InfuseLibraryStreamError(504, "TorBox не ответил вовремя."); }
    }

    async Task<ActionResult> RelayInfuseLibrary(ExternalPlaylist playlist, Uri cdn)
    {
        // Адрес CDN содержит ключ аккаунта TorBox. Передаём ответ потоком через Lampac.
        bool head = Request.Method == "HEAD";
        using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, cdn);
        if (RangeHeaderValue.TryParse(Request.Headers["Range"].ToString(), out var range)
            && range.Ranges.Count == 1 && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase))
            request.Headers.Range = range;
        if (RangeConditionHeaderValue.TryParse(Request.Headers["If-Range"].ToString(), out var condition))
            request.Headers.IfRange = condition;

        // Адрес уже проверен по домену CDN. Используем сетевой маршрут Lampac и штатную проверку TLS.
        using var video = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, HttpContext.RequestAborted);
        if (playlist.Revoked)
            return Error(410, "Плейлист Infuse отозван.");
        int status = (int)video.StatusCode;
        if (status is not (200 or 206 or 416))
            return Error(status == 404 ? 404 : 502, "Видео TorBox сейчас недоступно.");

        Response.StatusCode = status;
        Response.Headers["X-Accel-Buffering"] = "no";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.ContentType = "application/octet-stream";
        Response.ContentLength = video.Content.Headers.ContentLength;
        if (video.Headers.AcceptRanges.Contains("bytes"))
            Response.Headers["Accept-Ranges"] = "bytes";
        if (video.Content.Headers.ContentRange is { } contentRange)
            Response.Headers["Content-Range"] = contentRange.ToString();
        if (video.Headers.ETag is { } etag)
            Response.Headers["ETag"] = etag.ToString();
        if (video.Content.Headers.LastModified is { } modified)
            Response.Headers["Last-Modified"] = modified.ToString("R");
        if (!head)
            await video.Content.CopyToAsync(Response.Body, HttpContext.RequestAborted);
        return new EmptyResult();
    }

    ActionResult InfuseLibraryStreamError(int status, string message)
    {
        if (!Response.HasStarted && !HttpContext.RequestAborted.IsCancellationRequested)
            return Error(status, message);
        HttpContext.Abort();
        return new EmptyResult();
    }

    static bool InfuseLibraryFilename(string filename) =>
        !string.IsNullOrWhiteSpace(filename) && filename.Length <= 512 && filename != "." && filename != ".."
        && !filename.Any(character => char.IsControl(character) || "/\\:*?\"<>|".Contains(character));

    static string InfuseLibraryAccess(string key, string salt)
    {
        var bytes = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(infuseLibraryPrefix + salt));
        return infuseLibraryPrefix + Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
