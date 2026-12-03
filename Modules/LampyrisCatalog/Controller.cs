using System;
using System.Threading.Tasks;
using System.Threading;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Shared;
using Shared.Services;

namespace LampyrisCatalog;

public class CatalogController : BaseController
{
    private static readonly HttpClient SubtitleApi = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 2000000
    };

    private static readonly HttpClient CubApi = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 2000000
    };
    private static readonly SemaphoreSlim CubRequests = new SemaphoreSlim(8, 8);

    private static string SubdlKey()
    {
        foreach (var path in new[] { "subdl-api", "/root/opt/lampac/subdl-api" })
        {
            try { return System.IO.File.ReadAllText(path).Trim(); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return "";
    }

    private static Uri SubdlManifest()
    {
        foreach (var path in new[] { "init.conf", "/root/opt/lampac/init.conf" })
        {
            try
            {
                using var config = JsonDocument.Parse(System.IO.File.ReadAllText(path),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (config.RootElement.ValueKind == JsonValueKind.Object &&
                    config.RootElement.TryGetProperty("lampyris", out var section) && section.ValueKind == JsonValueKind.Object &&
                    section.TryGetProperty("subdl_manifest", out var setting) && setting.ValueKind == JsonValueKind.String &&
                    Uri.TryCreate(setting.GetString(), UriKind.Absolute, out var url) &&
                    url.Scheme == "https" && url.IsDefaultPort && url.UserInfo == "" && url.Query == "" && url.Fragment == "" &&
                    (url.Host == "api3.subdl.com" || url.Host == "stremio.subdl.com") &&
                    url.AbsolutePath.EndsWith("/manifest.json", StringComparison.Ordinal))
                    return url;
                return null;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (JsonException) { return null; }
        }
        return null;
    }

    [HttpGet("lampyris/subdl-status")]
    public ActionResult SubdlStatus() => Ok(new { configured = SubdlManifest() != null || SubdlKey().Length > 0 });

    [HttpGet("lampyris/subdl-search")]
    public async Task<ActionResult> SubdlSearch(string imdb, int season = 0, int episode = 0)
    {
        if (imdb == null || !Regex.IsMatch(imdb, @"\Att[0-9]{6,10}\z") || season < 0 || episode < 0)
            return BadRequest();
        var manifest = SubdlManifest();
        string key = manifest == null ? SubdlKey() : "";
        if (manifest == null && key.Length == 0) return NotFound();
        string query = "imdb_id=" + imdb + "&languages=RU,EN&unpack=1&type=" +
            (episode > 0 ? $"tv&season_number={season}&episode_number={episode}" : "movie");
        try
        {
            string media = episode > 0 ? $"series/{imdb}:{season}:{episode}" : $"movie/{imdb}";
            var endpoint = manifest == null
                ? new Uri("https://api.subdl.com/api/v1/subtitles?" + query + "&api_key=" + Uri.EscapeDataString(key))
                : new Uri(manifest, "subtitles/" + media + ".json");
            using var reply = await SubtitleApi.GetAsync(endpoint, HttpContext.RequestAborted);
            if (!reply.IsSuccessStatusCode) return StatusCode(502);
            string body = await reply.Content.ReadAsStringAsync();
            if (key.Length > 0 && body.Contains(key, StringComparison.Ordinal)) return StatusCode(502);
            return Content(body, "application/json");
        }
        catch (HttpRequestException) { return StatusCode(502); }
        catch (OperationCanceledException) { return StatusCode(504); }
    }

    [LampyrisCaching.PublicCatalogCache]
    [HttpGet("lampyris/cub/{*feed}")]
    public Task<ActionResult> Cub(string feed, string query, string sort, int page = 1)
    {
        feed ??= "";
        bool search = feed == "search/movie" || feed == "search/tv";
        bool allowed = feed.Length == 0 || Regex.IsMatch(feed,
            @"\A(?:top/(?:fire|hundred)/(?:movie|tv)|search/(?:movie|tv)|collections/[1-9][0-9]{0,9})\z");
        if (!allowed) return Task.FromResult<ActionResult>(NotFound());
        if (!ModelState.IsValid || page < 1 || page > 10000 ||
            (search && (string.IsNullOrWhiteSpace(query) || query.Length > 300)) ||
            (!search && query != null) ||
            (sort != null && (feed.Length != 0 || (sort != "now_playing" && sort != "latest"))))
            return Task.FromResult<ActionResult>(BadRequest());
        string parameters = "page=" + page;
        if (search) parameters += "&query=" + Uri.EscapeDataString(query);
        if (sort != null) parameters += "&sort=" + Uri.EscapeDataString(sort);
        return CubJson(new Uri("https://tmdb.cub.red/" + feed + "?" + parameters));
    }

    [LampyrisCaching.PublicCatalogCache]
    [HttpGet("lampyris/cub-collections")]
    public Task<ActionResult> CubCollections(int page = 1, string category = "new")
    {
        if (!ModelState.IsValid || page < 1 || page > 10000 || category != "new")
            return Task.FromResult<ActionResult>(BadRequest());
        return CubJson(new Uri("https://cub.best/api/collections/list?category=new&page=" + page));
    }

    private async Task<ActionResult> CubJson(Uri endpoint)
    {
        if (!await CubRequests.WaitAsync(0, HttpContext.RequestAborted)) return StatusCode(429);
        try
        {
            using var reply = await CubApi.GetAsync(endpoint, HttpContext.RequestAborted);
            if (!reply.IsSuccessStatusCode) return StatusCode(502);
            string body = await reply.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return StatusCode(502);
            return Content(body, "application/json");
        }
        catch (HttpRequestException) { return StatusCode(502); }
        catch (OperationCanceledException) { return StatusCode(504); }
        catch (JsonException) { return StatusCode(502); }
        finally { CubRequests.Release(); }
    }

    [HttpGet("lampyris/tmdb-status")]
    public ActionResult TmdbStatus() =>
        Ok(new { configured = !string.IsNullOrWhiteSpace(CoreInit.conf.cub?.api_key) });

    [HttpGet("lampyris/tmdb/{*feed}")]
    public async Task<ActionResult> Catalog(string feed, string query)
    {
        switch (feed)
        {
            case "trending/all/day":
            case "movie/now_playing":
            case "movie/popular":
            case "tv/popular":
            case "tv/top_rated":
                query = null;
                break;
            case "search/movie":
            case "search/tv":
                if (string.IsNullOrWhiteSpace(query) || query.Length > 300)
                    return BadRequest();
                break;
            default:
                return NotFound();
        }

        string key = CoreInit.conf.cub?.api_key;
        if (string.IsNullOrWhiteSpace(key))
            return StatusCode(503);
        string url = "https://api.themoviedb.org/3/" + feed
            + "?language=ru-RU&api_key=" + Uri.EscapeDataString(key);
        if (query != null)
            url += "&query=" + Uri.EscapeDataString(query.Trim());

        string result = await Http.Get(url);
        if (string.IsNullOrEmpty(result))
            return StatusCode(502);
        return Content(result, "application/json");
    }
}
