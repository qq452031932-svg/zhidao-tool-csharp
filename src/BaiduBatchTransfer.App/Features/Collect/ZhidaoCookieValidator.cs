using System.Net;
using System.Net.Http;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BaiduBatchTransfer.App.Features.Collect;

/// <summary>DefinitelyExpired 只在百度明确表示未登录时为真；网络或接口异常不算失效。</summary>
public sealed record ZhidaoCookieValidationResult(bool IsValid, string Message, bool DefinitelyExpired = false);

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
        if (result.IsValid || result.DefinitelyExpired)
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
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return Expired();
            if (!response.IsSuccessStatusCode)
                return new(false, "未能确认 Cookie：百度知道请求受限或服务暂不可用，请在浏览器确认登录后重试。");

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Unconfirmed();
            var data = root.TryGetProperty("data", out var nested) ? nested : root;
            if (!TryReadCode(root, out var code) && !TryReadCode(data, out code))
                return Unconfirmed();
            if (code is 401 or 403 or -1)
                return Expired();
            if (code != 200 || data.ValueKind != JsonValueKind.Object)
                return Unconfirmed();
            if (data.TryGetProperty("isLogin", out var login) && login.ValueKind == JsonValueKind.False)
                return Expired();
            // 拒绝把空的成功信封当成有效登录；hasPermission 是现有账号接口的契约字段。
            if (!data.TryGetProperty("hasPermission", out var permission) ||
                permission.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Unconfirmed();

            return new(true, permission.GetBoolean()
                ? "Cookie 验证通过，知道账号处于登录状态。"
                : "Cookie 验证通过；该账号无批量发布权限，采集不依赖此权限。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, "Cookie 验证超时，未能确认登录状态，请稍后重试。");
        }
        catch (HttpRequestException)
        {
            return new(false, "Cookie 验证网络请求失败，未能确认登录状态，请检查网络后重试。");
        }
        catch (JsonException)
        {
            return Unconfirmed();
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

        try
        {
            // 首页通常超过主接口的64KiB缓冲上限；流式读取仍有独立大小和超时限制。
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxHomepageBytes)
                return unconfirmed;

            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var body = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (body.Length + count > MaxHomepageBytes)
                    return unconfirmed;
                body.Write(buffer, 0, count);
            }

            return ParseHomepage(Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length)) ?? unconfirmed;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return unconfirmed;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or RegexMatchTimeoutException)
        {
            return unconfirmed;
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
            return new(true, "Cookie 验证通过，百度知道官网确认账号已登录（在线）。");
        if (loggedIn == false && name == string.Empty && id == string.Empty)
            return Expired();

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

    private static ZhidaoCookieValidationResult Expired() =>
        new(false, "Cookie 已失效或未登录，请登录百度知道后重新复制 Cookie。", DefinitelyExpired: true);

    private static ZhidaoCookieValidationResult Unconfirmed() =>
        new(false, "百度知道未返回可确认的账号信息，无法验证 Cookie；请在浏览器确认登录后重试。");
}
