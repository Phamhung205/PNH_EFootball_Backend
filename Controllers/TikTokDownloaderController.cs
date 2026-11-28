using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;

namespace Appwebbongda.Controllers;

[ApiController]
[Route("api/admin/tiktok")]
[Authorize(Policy = "TikTokAdmin")]
[EnableRateLimiting("tiktok")]
public sealed class TikTokDownloaderController(
    IHttpClientFactory clients,
    IMemoryCache cache,
    ILogger<TikTokDownloaderController> logger) : ControllerBase
{
    private const long MaxVideoBytes = 100 * 1024 * 1024;
    private static readonly Uri ProviderEndpoint = new("https://www.tikwm.com/api/");
    private static readonly HashSet<string> TikTokHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "tiktok.com", "www.tiktok.com", "m.tiktok.com", "vm.tiktok.com", "vt.tiktok.com"
    };
    private static readonly string[] MediaHosts =
    ["tikwm.com", "tiktokcdn.com", "tiktokcdn-us.com", "tiktokcdn-eu.com", "byteoversea.com", "ibytedtos.com", "muscdn.com"];

    public sealed class ResolveRequest
    {
        [Required, StringLength(2048)]
        public string Url { get; set; } = "";
    }

    public sealed class DownloadRequest
    {
        [Required, RegularExpression("^[A-F0-9]{48}$")]
        public string DownloadToken { get; set; } = "";
    }

    private sealed record DownloadTicket(string Owner, Uri MediaUrl, string FileName);

    [HttpPost("resolve")]
    public async Task<IActionResult> Resolve(ResolveRequest request, CancellationToken cancellationToken)
    {
        if (!TryVideoUrl(ExtractUrl(request.Url), out var videoUrl))
            return BadRequest(new { message = "Vui lòng nhập link video TikTok hợp lệ (https://...)." });

        var owner = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (string.IsNullOrEmpty(owner)) return Unauthorized();

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["url"] = videoUrl!.AbsoluteUri,
                ["hd"] = "1"
            });
            var client = clients.CreateClient("tiktok-downloader");
            using var response = await client.PostAsync(ProviderEndpoint, form, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("TikTok resolve: provider returned HTTP {Status}", (int)response.StatusCode);
                return StatusCode(502, new { message = "Dịch vụ lấy video đang bận. Vui lòng thử lại sau." });
            }

            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token);
            var root = json.RootElement;
            if (!root.TryGetProperty("code", out var code) || !code.TryGetInt32(out var resultCode)
                || resultCode != 0 || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object)
                return UnprocessableEntity(new { message = "Không lấy được video. Kiểm tra link và bảo đảm video đang công khai." });

            if (data.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array && images.GetArrayLength() > 0)
                return UnprocessableEntity(new { message = "Link này là bài đăng ảnh. Tính năng hiện hỗ trợ video TikTok." });

            // play/hdplay are the original videos. Never fall back to wmplay (watermarked).
            var hd = Text(data, "hdplay");
            var media = !string.IsNullOrWhiteSpace(hd) ? hd : Text(data, "play");
            if (!TryMediaUrl(media, out var mediaUrl))
                return UnprocessableEntity(new { message = "Video này chưa có bản tải không logo khả dụng." });

            var size = Number(data, !string.IsNullOrWhiteSpace(hd) ? "hd_size" : "size");
            if (size > MaxVideoBytes)
                return StatusCode(413, new { message = "Video vượt giới hạn tải 100 MB." });

            var id = Text(data, "id");
            if (!Regex.IsMatch(id, "^[0-9]{1,30}$")) id = Guid.NewGuid().ToString("N");
            var fileName = $"TikTok_{id}.mp4";
            var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            cache.Set($"tiktok:{ticket}", new DownloadTicket(owner, mediaUrl!, fileName), TimeSpan.FromMinutes(15));
            var author = data.TryGetProperty("author", out var authorData) && authorData.ValueKind == JsonValueKind.Object
                ? Text(authorData, "nickname") : "";
            var cover = TryMediaUrl(Text(data, "cover"), out var coverUrl) ? coverUrl!.AbsoluteUri : "";
            Response.Headers.CacheControl = "no-store";
            return Ok(new
            {
                downloadToken = ticket,
                downloadUrl = $"/api/admin/tiktok/file/{ticket}",
                fileName,
                title = Text(data, "title"),
                author,
                coverUrl = cover,
                duration = Number(data, "duration"),
                sizeBytes = size,
                quality = string.IsNullOrWhiteSpace(hd) ? "SD" : "HD"
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(504, new { message = "Lấy video quá lâu. Vui lòng thử lại." });
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            logger.LogWarning("TikTok resolve failed: {ErrorType}", ex.GetType().Name);
            return StatusCode(502, new { message = "Chưa kết nối được dịch vụ lấy video. Vui lòng thử lại sau." });
        }
    }

    // Desktop: POST + JWT (giu tuong thich). Dien thoai: dung GET file/{token} ben duoi.
    [HttpPost("download")]
    public async Task<IActionResult> Download(DownloadRequest request, CancellationToken cancellationToken)
    {
        var owner = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (!cache.TryGetValue<DownloadTicket>($"tiktok:{request.DownloadToken}", out var ticket)
            || ticket is null || ticket.Owner != owner)
            return NotFound(new { message = "Link tải đã hết hạn. Bấm “Lấy video” để tạo link mới." });

        return await StreamTicket(ticket, cancellationToken);
    }

    // DIEN THOAI: trinh duyet tai thang ve may (download manager) - khong qua bo nho JavaScript,
    // khong can header Authorization. Quyen truy cap = token ngau nhien 192-bit do admin vua tao
    // (het han sau 15 phut), nen day la "capability URL" chi chua video TikTok cong khai.
    [HttpGet("file/{token}")]
    [AllowAnonymous]
    [DisableRateLimiting]
    public async Task<IActionResult> DownloadFile(string token, CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(token ?? "", "^[A-F0-9]{48}$")
            || !cache.TryGetValue<DownloadTicket>($"tiktok:{token}", out var ticket) || ticket is null)
            return NotFound(new { message = "Link tải đã hết hạn. Quay lại web, bấm “Lấy video” để tạo link mới." });

        return await StreamTicket(ticket, cancellationToken);
    }

    // PHAT TRUC TIEP tu CDN ve client (truoc day: tai het ve file tam tren server roi moi gui,
    // client doi lau khong co byte nao -> proxy/mang di dong cat ket noi -> loi 502/504).
    private async Task<IActionResult> StreamTicket(DownloadTicket ticket, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var client = clients.CreateClient("tiktok-downloader");
            using var response = await GetMedia(client, ticket.MediaUrl, timeout.Token);
            if (response is null || !response.IsSuccessStatusCode)
            {
                logger.LogWarning("TikTok media fetch failed: HTTP {Status} host={Host}",
                    response is null ? 0 : (int)response.StatusCode, ticket.MediaUrl.Host);
                return StatusCode(502, new { message = "Link video không còn khả dụng. Bấm “Lấy video” rồi thử lại." });
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (!(mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                  || mediaType.Contains("octet-stream", StringComparison.OrdinalIgnoreCase)))
            {
                logger.LogWarning("TikTok media unexpected content-type: {Type}", mediaType);
                return StatusCode(502, new { message = "Dịch vụ trả về định dạng không phải video MP4." });
            }

            var length = response.Content.Headers.ContentLength;
            if (length > MaxVideoBytes)
                return StatusCode(413, new { message = "Video vượt giới hạn tải 100 MB." });

            Response.Headers.CacheControl = "no-store";
            Response.ContentType = "video/mp4";
            Response.Headers.ContentDisposition = $"attachment; filename=\"{ticket.FileName}\"";
            if (length.HasValue) Response.ContentLength = length;

            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, timeout.Token)) > 0)
            {
                total += read;
                if (total > MaxVideoBytes) { HttpContext.Abort(); return new EmptyResult(); }
                await Response.Body.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
            }
            if (total == 0 && !Response.HasStarted)
                return StatusCode(502, new { message = "Video trả về trống. Vui lòng lấy video lại." });
            return new EmptyResult();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (Response.HasStarted) { HttpContext.Abort(); return new EmptyResult(); }
            return StatusCode(504, new { message = "Tải video quá lâu. Vui lòng thử lại." });
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            logger.LogWarning("TikTok download failed: {ErrorType} {Message}", ex.GetType().Name, ex.Message);
            if (Response.HasStarted) { HttpContext.Abort(); return new EmptyResult(); }
            return StatusCode(502, new { message = "Tải video thất bại. Vui lòng thử lại." });
        }
    }

    private static async Task<HttpResponseMessage?> GetMedia(HttpClient client, Uri uri, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (!TryMediaUrl(uri.AbsoluteUri, out _)) return null;
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Referrer = new Uri("https://www.tikwm.com/");
            req.Headers.TryAddWithoutValidation("Accept", "video/mp4,video/*;q=0.9,*/*;q=0.8");
            var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null) return null;
            uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
        }
        return null;
    }

    // Dien thoai: nut "Chia se" cua TikTok copy ca cau chu kem link -> lay ra link https dau tien.
    private static string ExtractUrl(string? value)
    {
        var text = value?.Trim() ?? "";
        var match = Regex.Match(text, @"https?://[^\s]+", RegexOptions.IgnoreCase);
        return match.Success ? match.Value.TrimEnd('.', ',', ')', ']', '!', '?', '"', '\'') : text;
    }

    private static bool TryVideoUrl(string value, out Uri? uri)
    {
        return Uri.TryCreate(value?.Trim(), UriKind.Absolute, out uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
            && TikTokHosts.Contains(uri.IdnHost) && uri.AbsolutePath.Length > 1;
    }

    private static bool TryMediaUrl(string value, out Uri? uri)
    {
        // Some TikWM responses use relative links; only resolve these against TikWM.
        if (value.StartsWith('/') && !value.StartsWith("//")) value = new Uri(ProviderEndpoint, value).AbsoluteUri;
        if (!Uri.TryCreate(value, UriKind.Absolute, out uri)
            || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        var hostName = uri.IdnHost;
        return MediaHosts.Any(host => hostName.Equals(host, StringComparison.OrdinalIgnoreCase)
            || hostName.EndsWith($".{host}", StringComparison.OrdinalIgnoreCase));
    }

    private static string Text(JsonElement data, string key)
    {
        return data.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ToString() : "";
    }

    private static long Number(JsonElement data, string key) => long.TryParse(Text(data, key), out var value) ? value : 0;
}