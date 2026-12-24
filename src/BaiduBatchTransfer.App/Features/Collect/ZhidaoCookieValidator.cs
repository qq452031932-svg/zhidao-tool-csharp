using System.Net;
using System.Net.Http;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BaiduBatchTransfer.App.Features.Collect;

/// <summary>DefinitelyExpired 只在百度明确表示未登录时为真；网络或接口异常不算失效。</summary>
public sealed record ZhidaoCookieValidationResult(bool IsValid, string Message, bool DefinitelyExpired = false)
{
    internal bool NeedsReview { get; init; }
    // 仅由固定诊断词和数值状态码组成，不传递响应原文、备注或异常信息。
    internal string Diagnostic { get; init; } = "";
}

public interface IZhidaoCookieValidator
{
    Task<ZhidaoCookieValidationResult> ValidateAsync(string cookie, CancellationToken cancellationToken);
}

/// <summary>只读查询知道账号信息；不启动采集，不上传文件，不输出 Cookie 或服务端原文。</summary>
public sealed class ZhidaoCookieValidator : IZhidaoCookieValidator
{
    private const int MaxHomepageBytes = 512 * 1024;
    private static readonly Regex UserContextPattern = new(
        """F\.context\(\s*(['"])user\1\s*,\s*""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // 与 Python lxds.zhidao_bulk 的账号信息查询使用同一接口和直连约定。
    private static readonly HttpClient SharedClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 64 * 1024,
    };

    private readonly HttpClient client;

    public ZhidaoCookieValidator(HttpClient? client = null) => this.client = client ?? SharedClient;

    public async Task<ZhidaoCookieValidationResult> ValidateAsync(string cookie, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(cookie))
            return new(false, "请先填入知道账号的 Cookie。");
        if (cookie.Contains('\r') || cookie.Contains('\n'))
            return new(false, "Cookie 含有换行，请重新粘贴完整的 Cookie 请求头内容。");

        var result = await ValidateBulkAccountAsync(cookie, cancellationToken).ConfigureAwait(false);
        if (result.IsValid || result.DefinitelyExpired || result.NeedsReview)
            return result;

        // 业务接口的数据错误不代表掉线；只用知道官网自身的登录证据复核。
        return await ValidateHomepageAsync(cookie, result, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ZhidaoCookieValidationResult> ValidateBulkAccountAsync(
        string cookie, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://zhidao.baidu.com/qa/api/bulkqa/userinfo");
        request.Headers.Add("Cookie", cookie.Trim());
        request.Headers.Add("Accept", "application/json, text/plain, */*");
        request.Headers.Add("Accept-Language", "zh-CN,zh;q=0.9");
        request.Headers.Add("Origin", "https://zhidao.baidu.com");
        request.Headers.Referrer = new Uri("https://zhidao.baidu.com/b/batch/batch-upload");

        try
        {
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var status = $"接口 HTTP {(int)response.StatusCode}";
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                return Review($"{status}，请求受限");
            if (!response.IsSuccessStatusCode)
                return Unconfirmed(status);

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Unconfirmed($"{status}，响应格式异常");
            var data = root.TryGetProperty("data", out var nested) ? nested : root;
            if (!TryReadCode(root, out var code) && !TryReadCode(data, out code))
                return Unconfirmed($"{status}，未返回业务码");
            var diagnostic = $"{status}，业务码 {code}";
            if (code is 401 or 403 or -1)
                return Review($"{diagnostic}，{(code == -1 ? "接口异常" : "请求被拒绝")}");
            if (code != 200 || data.ValueKind != JsonValueKind.Object)
                return Unconfirmed(diagnostic);
            if (data.TryGetProperty("isLogin", out var login) && login.ValueKind == JsonValueKind.False)
                return Expired($"{diagnostic}，接口明确未登录");
            // 拒绝把空的成功信封当成有效登录；hasPermission 是现有账号接口的契约字段。
            if (!data.TryGetProperty("hasPermission", out var permission) ||
                permission.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Unconfirmed($"{diagnostic}，账号信息不完整");

            return new(true, permission.GetBoolean()
                ? "Cookie 验证通过，知道账号处于登录状态。"
                : "Cookie 验证通过；该账号无批量发布权限，采集不依赖此权限。") { Diagnostic = diagnostic };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unconfirmed("接口超时");
        }
        catch (HttpRequestException)
        {
            return Unconfirmed("接口网络请求失败");
        }
        catch (JsonException)
        {
            return Unconfirmed("接口响应解析失败");
        }
    }

    private async Task<ZhidaoCookieValidationResult> ValidateHomepageAsync(
        string cookie, ZhidaoCookieValidationResult unconfirmed, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://zhidao.baidu.com/");
        request.Headers.Add("Cookie", cookie.Trim());
        request.Headers.Add("Accept", "text/html");
        request.Headers.Add("Accept-Language", "zh-CN,zh;q=0.9");
        request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) " +
            "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        request.Headers.CacheControl = new() { NoCache = true };

        ZhidaoCookieValidationResult Unknown(string reason) =>
            Unconfirmed($"{unconfirmed.Diagnostic}，{reason}");

        try
        {
            // 首页通常超过主接口的64KiB缓冲上限；流式读取仍有独立大小和超时限制。
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Unknown($"官网 HTTP {(int)response.StatusCode}");
            if (response.Content.Headers.ContentLength > MaxHomepageBytes)
                return Unknown("官网响应过大");

            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var body = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (body.Length + count > MaxHomepageBytes)
                    return Unknown("官网响应过大");
                body.Write(buffer, 0, count);
            }

            var result = ParseHomepage(Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length));
            return result is null ? Unknown("官网登录状态不明确")
                : result with { Diagnostic = $"{unconfirmed.Diagnostic}，{result.Diagnostic}" };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unknown("官网请求超时");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            return Unknown("官网网络请求失败");
        }
        catch (Exception error) when (error is JsonException or RegexMatchTimeoutException)
        {
            return Unknown("官网响应解析失败");
        }
    }

    private static ZhidaoCookieValidationResult? ParseHomepage(string html)
    {
        var match = UserContextPattern.Match(html);
        if (!match.Success)
            return null;

        // 让JSON解析器处理嵌套和转义字符，不用正则截取可能含括号的用户名。
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(html[(match.Index + match.Length)..]));
        using var document = JsonDocument.ParseValue(ref reader);
        var user = document.RootElement;
        if (user.ValueKind != JsonValueKind.Object || !user.TryGetProperty("isLogin", out var login))
            return null;

        bool? loggedIn = login.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when login.TryGetInt32(out var value) && value is 0 or 1 => value == 1,
            JsonValueKind.String when login.GetString() == "1" => true,
            JsonValueKind.String when login.GetString() is "" or "0" => false,
            _ => null,
        };
        var name = ReadString(user, "name");
        var id = ReadString(user, "id");
        if (loggedIn == true && (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(id)))
            return new(true, "Cookie 验证通过，百度知道官网确认账号已登录（在线）。") { Diagnostic = "官网已登录" };
        if (loggedIn == false && name == string.Empty && id == string.Empty)
            return Expired("官网未登录");

        return null;
    }

    private static string? ReadString(JsonElement user, string property) =>
        user.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool TryReadCode(JsonElement value, out int code)
    {
        code = 0;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty("code", out var field) &&
            (field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out code) ||
             field.ValueKind == JsonValueKind.String && int.TryParse(field.GetString(), out code));
    }

    private static ZhidaoCookieValidationResult Expired(string reason) =>
        new(false, $"{reason}。请在百度知道确认登录状态。", DefinitelyExpired: true) { Diagnostic = reason };

    private static ZhidaoCookieValidationResult Review(string reason) =>
        new(false, $"{reason}。无法确定是否掉线，已暂停使用该账号。") { NeedsReview = true, Diagnostic = reason };

    private static ZhidaoCookieValidationResult Unconfirmed(string reason) =>
        new(false, $"{reason}。暂时无法验证，请稍后重试。") { Diagnostic = reason };
}
