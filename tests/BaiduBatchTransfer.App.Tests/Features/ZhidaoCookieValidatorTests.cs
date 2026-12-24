using System.Net;
using System.Net.Http;
using BaiduBatchTransfer.App.Features.Collect;

namespace BaiduBatchTransfer.App.Tests.Features;

public sealed class ZhidaoCookieValidatorTests
{
    [Theory]
    [InlineData("{\"code\":200,\"data\":{\"hasPermission\":true}}", true)]
    [InlineData("{\"code\":200,\"data\":{\"hasPermission\":false}}", true)]
    [InlineData("{\"code\":401,\"message\":\"未登录\"}", false)]
    [InlineData("{\"code\":403}", false)]
    [InlineData("{\"code\":-1}", false)]
    [InlineData("{\"code\":200,\"data\":{\"isLogin\":false,\"hasPermission\":false}}", false)]
    [InlineData("{\"code\":200,\"data\":{}}", false)]
    [InlineData("{\"code\":200,\"data\":null}", false)]
    [InlineData("{}", false)]
    [InlineData("[]", false)]
    [InlineData("<html>请完成安全验证</html>", false)]
    public async Task ValidationRequiresARecognizedAccountResponse(string body, bool expectedValid)
    {
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("BDUSS=private-test-cookie", Assert.Single(request.Headers.GetValues("Cookie")));
            if (request.RequestUri!.AbsoluteUri == "https://zhidao.baidu.com/")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("<html>请完成安全验证</html>") });
            Assert.Equal("https://zhidao.baidu.com/qa/api/bulkqa/userinfo", request.RequestUri.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }));

        var result = await new ZhidaoCookieValidator(client)
            .ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

        Assert.Equal(expectedValid, result.IsValid);
        Assert.Equal(expectedValid, result.Message.Contains("验证通过", StringComparison.Ordinal));
        Assert.DoesNotContain("private-test-cookie", result.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task HttpFailuresCannotBecomeSuccessfulValidation(HttpStatusCode status)
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(
            new HttpResponseMessage(status)
            {
                Content = new StringContent("{\"code\":200,\"data\":{\"hasPermission\":true}}"),
            })));
        var result = await new ZhidaoCookieValidator(client).ValidateAsync("BDUSS=test", CancellationToken.None);
        Assert.False(result.IsValid);
        Assert.DoesNotContain("验证通过", result.Message);
    }

    [Fact]
    public async Task NetworkErrorsAndTimeoutsDoNotExposeCookieOrClaimSuccess()
    {
        foreach (var error in new Exception[]
                 { new HttpRequestException("BDUSS=private-test-cookie"), new TaskCanceledException() })
        {
            using var client = new HttpClient(new Handler((_, _) => Task.FromException<HttpResponseMessage>(error)));
            var result = await new ZhidaoCookieValidator(client)
                .ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);
            Assert.False(result.IsValid);
            Assert.DoesNotContain("private-test-cookie", result.ToString());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("BDUSS=test\r\nInjected: header")]
    public async Task InvalidInputNeverSendsARequest(string cookie)
    {
        using var client = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Must not send")));
        Assert.False((await new ZhidaoCookieValidator(client).ValidateAsync(cookie, CancellationToken.None)).IsValid);
    }

    [Theory]
    [InlineData("\"1\"")]
    [InlineData("1")]
    [InlineData("true")]
    public async Task BulkDataErrorFallsBackToZhidaoHomepageLogin(string loginFlag)
    {
        var calls = new List<string>();
        using var client = CreateFallbackClient(
            "<html><script>F.context('user', {\"isLogin\":" + loginFlag +
            ",\"name\":\"synthetic-user\",\"id\":\"\"});</script></html>", calls);

        var result = await new ZhidaoCookieValidator(client)
            .ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

        Assert.True(result.IsValid);
        Assert.False(result.DefinitelyExpired);
        Assert.Contains("百度知道", result.Message);
        Assert.Contains("已登录", result.Message);
        Assert.DoesNotContain("synthetic-user", result.ToString());
        Assert.DoesNotContain("private-test-cookie", result.ToString());
        Assert.Equal(["/qa/api/bulkqa/userinfo", "/"], calls);
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"0\"")]
    [InlineData("0")]
    [InlineData("false")]
    public async Task HomepageExplicitlyLoggedOutMarksCookieExpired(string loginFlag)
    {
        using var client = CreateFallbackClient(
            "F.context('user', {\"isLogin\":" + loginFlag + ",\"name\":\"\",\"id\":\"\"});", []);

        var result = await new ZhidaoCookieValidator(client).ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.True(result.DefinitelyExpired);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>请完成安全验证</html>")]
    [InlineData("{\"isLogin\":1,\"name\":\"synthetic-user\"}")]
    [InlineData("F.context('user', {});")]
    [InlineData("F.context('user', {\"name\":\"\",\"id\":\"\"});")]
    [InlineData("F.context('user', {\"isLogin\":null,\"name\":\"\",\"id\":\"\"});")]
    [InlineData("F.context('user', {\"isLogin\":2,\"name\":\"synthetic-user\"});")]
    [InlineData("F.context('user', {\"isLogin\":\"1\",\"name\":\"\",\"id\":\"\"});")]
    [InlineData("F.context('user', {\"isLogin\":\"\"});")]
    [InlineData("F.context('user', {\"isLogin\":0,\"name\":\"synthetic-user\",\"id\":\"\"});")]
    [InlineData("F.context('user', {\"isLogin\":\"1\",broken});")]
    public async Task MissingOrAmbiguousHomepageEvidenceRemainsUnconfirmed(string homepage)
    {
        using var client = CreateFallbackClient(homepage, []);

        var result = await new ZhidaoCookieValidator(client).ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.False(result.DefinitelyExpired);
    }

    [Fact]
    public async Task HomepageParserHandlesMultilineContextAndEscapedUserName()
    {
        using var client = CreateFallbackClient("""
            <script>F.context("user", {
              "isLogin": "1",
              "name": "synthetic-\"});{user",
              "id": ""
            });</script>
            """, []);

        var result = await new ZhidaoCookieValidator(client).ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

        Assert.True(result.IsValid);
        Assert.DoesNotContain("synthetic-", result.Message);
    }

    [Theory]
    [InlineData(80 * 1024, true)]
    [InlineData(600 * 1024, false)]
    public async Task HomepageHasItsOwnBoundedReadAboveBulkResponseLimit(int padding, bool expectedValid)
    {
        using var client = CreateFallbackClient(new string(' ', padding) +
            "F.context('user', {\"isLogin\":\"1\",\"name\":\"synthetic-user\",\"id\":\"\"});", []);
        client.MaxResponseContentBufferSize = 64 * 1024;

        var result = await new ZhidaoCookieValidator(client).ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

        Assert.Equal(expectedValid, result.IsValid);
        Assert.False(result.DefinitelyExpired);
    }

    [Theory]
    [InlineData("{\"code\":200,\"data\":{\"hasPermission\":true}}", true, false)]
    [InlineData("{\"code\":200,\"data\":{\"hasPermission\":false}}", true, false)]
    [InlineData("{\"code\":200,\"data\":{\"isLogin\":false}}", false, true)]
    [InlineData("{\"code\":401}", false, false)]
    [InlineData("{\"code\":403}", false, false)]
    [InlineData("{\"code\":-1}", false, false)]
    [InlineData("{\"data\":{\"code\":\"403\"}}", false, false)]
    public async Task BusinessErrorsAloneCannotProveLogoutOrTriggerMoreRequests(string body, bool valid, bool expired)
    {
        var calls = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            calls++;
            Assert.Equal("/qa/api/bulkqa/userinfo", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }));

        var result = await new ZhidaoCookieValidator(client).ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

        Assert.Equal(valid, result.IsValid);
        Assert.Equal(expired, result.DefinitelyExpired);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task HttpRejectionStopsAndRequiresReview(HttpStatusCode status)
    {
        var calls = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("private-response") });
        }));
        var result = await new ZhidaoCookieValidator(client).ValidateAsync("BDUSS=test", CancellationToken.None);
        Assert.False(result.IsValid);
        Assert.False(result.DefinitelyExpired);
        Assert.Contains($"HTTP {(int)status}", result.Message);
        Assert.DoesNotContain("private-response", result.ToString());
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task FailedHomepageResponseDoesNotProveLoginOrExpiry(HttpStatusCode status)
    {
        using var client = CreateFallbackClient(
            "F.context('user', {\"isLogin\":\"1\",\"name\":\"synthetic-user\",\"id\":\"\"});", [], status);

        var result = await new ZhidaoCookieValidator(client).ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.False(result.DefinitelyExpired);
    }

    [Fact]
    public async Task HomepageNetworkErrorsDoNotExposeCookieOrMarkExpired()
    {
        foreach (var error in new Exception[]
                 { new HttpRequestException("private-test-cookie"), new TaskCanceledException() })
        {
            using var client = new HttpClient(new Handler((request, _) =>
                request.RequestUri!.AbsolutePath == "/"
                    ? Task.FromException<HttpResponseMessage>(error)
                    : Task.FromResult(BulkDataError())));

            var result = await new ZhidaoCookieValidator(client).ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

            Assert.False(result.IsValid);
            Assert.False(result.DefinitelyExpired);
            Assert.DoesNotContain("private-test-cookie", result.ToString());
        }
    }

    [Fact]
    public async Task CallerCancellationDuringHomepageCheckIsPropagated()
    {
        using var cancellation = new CancellationTokenSource();
        using var client = new HttpClient(new Handler((request, token) =>
        {
            if (request.RequestUri!.AbsolutePath != "/") return Task.FromResult(BulkDataError());
            cancellation.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ZhidaoCookieValidator(client).ValidateAsync("BDUSS=private-test-cookie", cancellation.Token));
    }

    [Fact]
    public async Task HomepageLoggedInAccountWithOnlyIdIsValid()
    {
        var calls = new List<string>();
        using var client = CreateFallbackClient(
            "F.context('user', {\"isLogin\":\"1\",\"name\":\"\",\"id\":\"synthetic-id\"});", calls);

        var result = await new ZhidaoCookieValidator(client)
            .ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

        Assert.True(result.IsValid);
        Assert.False(result.DefinitelyExpired);
        Assert.DoesNotContain("synthetic-id", result.ToString());
        Assert.DoesNotContain("private-test-cookie", result.ToString());
        Assert.Equal(["/qa/api/bulkqa/userinfo", "/"], calls);
    }

    [Theory]
    [InlineData("F.context('user', {\"isLogin\":0,\"name\":\"\"});")]
    [InlineData("F.context('user', {\"isLogin\":0,\"id\":\"\"});")]
    public async Task LoggedOutFlagWithMissingAccountFieldRemainsUnconfirmed(string homepage)
    {
        var calls = new List<string>();
        using var client = CreateFallbackClient(homepage, calls);

        var result = await new ZhidaoCookieValidator(client)
            .ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.False(result.DefinitelyExpired);
        Assert.Equal(["/qa/api/bulkqa/userinfo", "/"], calls);
    }

    [Fact]
    public async Task HomepageReadWithoutContentLengthStopsAtTheSizeLimit()
    {
        var body = System.Text.Encoding.UTF8.GetBytes(new string(' ', 600 * 1024) +
            "F.context('user', {\"isLogin\":\"1\",\"name\":\"synthetic-user\",\"id\":\"\"});");
        using var stream = new NonSeekableReadStream(body);
        var calls = new List<string>();
        using var client = new HttpClient(new Handler((request, _) =>
        {
            calls.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath == "/qa/api/bulkqa/userinfo")
                return Task.FromResult(BulkDataError());
            Assert.Equal("/", request.RequestUri.AbsolutePath);
            var content = new StreamContent(stream);
            Assert.Null(content.Headers.ContentLength);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));
        client.MaxResponseContentBufferSize = 64 * 1024;

        var result = await new ZhidaoCookieValidator(client)
            .ValidateAsync("BDUSS=private-test-cookie", CancellationToken.None);

        Assert.False(result.IsValid);
        Assert.False(result.DefinitelyExpired);
        Assert.Equal(["/qa/api/bulkqa/userinfo", "/"], calls);
        Assert.True(stream.BytesRead > 0);
        Assert.True(stream.BytesRead < body.Length, "The bounded read must stop before consuming the entire oversized stream.");
    }

    [Fact]
    public async Task CallerCancellationAfterHomepageHeadersReachesTheBodyRead()
    {
        using var cancellation = new CancellationTokenSource();
        var bodyReadStarted = false;
        using var stream = new NonSeekableReadStream([1], token =>
        {
            bodyReadStarted = true;
            Assert.True(token.CanBeCanceled);
            cancellation.Cancel();
            Assert.True(token.IsCancellationRequested, "The body read must receive a token linked to caller cancellation.");
            token.ThrowIfCancellationRequested();
        });
        var calls = new List<string>();
        using var client = new HttpClient(new Handler((request, _) =>
        {
            calls.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath == "/qa/api/bulkqa/userinfo")
                return Task.FromResult(BulkDataError());
            Assert.Equal("/", request.RequestUri.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StreamContent(stream) });
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ZhidaoCookieValidator(client).ValidateAsync("BDUSS=private-test-cookie", cancellation.Token));

        Assert.True(bodyReadStarted);
        Assert.Equal(["/qa/api/bulkqa/userinfo", "/"], calls);
    }

    private static HttpClient CreateFallbackClient(string homepage, List<string> calls,
        HttpStatusCode homepageStatus = HttpStatusCode.OK) => new(new Handler((request, _) =>
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https", request.RequestUri!.Scheme);
        Assert.Equal("zhidao.baidu.com", request.RequestUri.Host);
        Assert.Equal("BDUSS=private-test-cookie", Assert.Single(request.Headers.GetValues("Cookie")));
        calls.Add(request.RequestUri.AbsolutePath);
        if (request.RequestUri.AbsolutePath == "/qa/api/bulkqa/userinfo") return Task.FromResult(BulkDataError());
        Assert.Equal("/", request.RequestUri.AbsolutePath);
        return Task.FromResult(new HttpResponseMessage(homepageStatus) { Content = new StringContent(homepage) });
    }));

    private static HttpResponseMessage BulkDataError() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"code\":100005,\"msg\":\"数据错误\"}"),
    };

    private sealed class NonSeekableReadStream(byte[] content, Action<CancellationToken>? onRead = null) : Stream
    {
        private readonly MemoryStream inner = new(content, writable: false);

        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            onRead?.Invoke(CancellationToken.None);
            var read = inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onRead?.Invoke(cancellationToken);
            var read = await inner.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            return read;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
