using System.Net;
using System.Text;
using BaiduBatchTransfer.BaiduAdapter.Http;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.BaiduAdapter.Tests;

public sealed class BaiduWebApiClientTests
{
    [Theory]
    [InlineData("""{"duplicated":{"list":[{"path":"/example"}]}}""", BaiduErrorKind.DuplicateSkipped)]
    [InlineData("""{"duplicated":{"list":[]},"non_vip_limit":500}""", BaiduErrorKind.FileCountLimitExceeded)]
    [InlineData("""{"target_file_nums_limit":"100"}""", BaiduErrorKind.FileCountLimitExceeded)]
    [InlineData("""{"duplicated":{"list":[{"path":" "}]}}""", BaiduErrorKind.UnknownResponse)]
    [InlineData("""{"target_file_nums":200}""", BaiduErrorKind.UnknownResponse)]
    public async Task TransferCompoundErrorIsClassifiedWithoutResubmission(string extra, BaiduErrorKind expected)
    {
        var handler = new ScriptedHandler(Json("""{"errno":0,"result":{"bdstoken":"test"}}"""),
            Html("""<script>window.yunData={"shareid":42,"share_uk":88,"file_list":{"list":[{"fs_id":11,"server_filename":"课程","isdir":1}]}};</script>"""),
            Json("{\"errno\":12," + extra[1..]));
        var result = await new BaiduWebApiClient(handler).SaveWholeShareAsync(Session(),
            new ShareReference("1share", "https://pan.baidu.com/s/1share"),
            new RemoteDirectory("9",new RemotePath("/目标")),DuplicatePolicy.Rename,default);
        Assert.Equal(expected, result.ErrorKind);
        Assert.Equal(expected == BaiduErrorKind.UnknownResponse ? SubmissionAcceptance.Unknown :
            SubmissionAcceptance.DefinitelyNotAccepted, result.SubmissionAcceptance);
        Assert.Single(handler.Requests, r => r.Uri.AbsolutePath == "/share/transfer");
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task AdInsertion_CopiesOnceWithFailOnConflictAndChecksDestination()
    {
        var handler = new ScriptedHandler(Json("""{"errno":0,"result":{"bdstoken":"test"}}"""),
            Json("""{"errno":0,"list":[{"fs_id":1,"path":"/asset/readme.pdf","isdir":0,"md5":"x"}]}"""),
            Json("""{"errno":0,"info":[{"errno":0}]}"""),
            Json("""{"errno":0,"list":[{"fs_id":3,"path":"/dest/readme.pdf","isdir":0,"md5":"x"}]}"""));
        var drive = await new BaiduWebApiClient(handler).OpenPromotionDriveAsync(Session(), default);
        var file = Assert.Single(await drive.ListAsync("/asset", default));
        await drive.CopyAsync(file, new("2", "/dest", true), default);
        var write = Assert.Single(handler.Requests, r => r.Uri.AbsolutePath == "/api/filemanager");
        Assert.Contains("opera=copy", write.Uri.Query);
        Assert.Contains("ondup=fail", write.Body);
        Assert.DoesNotContain("overwrite", write.Body);
        Assert.Equal("/api/list", handler.Requests.Last().Uri.AbsolutePath);
    }

    [Fact]
    public async Task AdInsertion_DoesNotInferTargetFromExistingSameNameAfterMissingReceipt()
    {
        var handler = new ScriptedHandler(Json("""{"errno":0,"result":{"bdstoken":"test"}}"""),
            Html("""<script>window.yunData={"shareid":42,"share_uk":88,"file_list":{"list":[{"fs_id":11,"server_filename":"课程","isdir":1}]}};</script>"""),
            Json("""{"errno":0}"""));
        var result = await new BaiduWebApiClient(handler).SaveWholeShareAsync(Session(),
            new ShareReference("1share", "https://pan.baidu.com/s/1share") { RequireTransferReceiptIds = true },
            new RemoteDirectory("9",new RemotePath("/目标")),DuplicatePolicy.Rename,default);
        Assert.False(result.IsSuccess);
        Assert.Single(handler.Requests, r => r.Uri.AbsolutePath == "/share/transfer");
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath == "/api/list");
    }

    [Fact]
    public async Task AdInsertion_ConflictDoesNotTriggerAnotherWrite()
    {
        var handler = new ScriptedHandler(Json("""{"errno":0,"result":{"bdstoken":"test"}}"""),
            Json("""{"errno":12,"info":[{"errno":-8}]}"""));
        var drive = await new BaiduWebApiClient(handler).OpenPromotionDriveAsync(Session(), default);
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.CopyAsync(new("1","/asset/doc.pdf",false),
            new("2","/dest",true),default));
        Assert.Single(handler.Requests, r => r.Uri.AbsolutePath == "/api/filemanager");
    }

    [Fact]
    public async Task FileExclusion_PreviewAndTransferKeepOnlyApprovedFiles()
    {
        const string token = """{"errno":0,"result":{"bdstoken":"test"}}""";
        const string html = """<script>window.yunData={"shareid":42,"share_uk":88,"file_list":{"list":[{"fs_id":11,"server_filename":"课程","isdir":1}]}};</script>""";
        const string root = """{"errno":0,"list":[{"fs_id":11,"server_filename":"课程","isdir":1,"path":"/课程"}]}""";
        const string children = """{"errno":0,"list":[{"fs_id":12,"server_filename":"推广.url","size":123,"isdir":0},{"fs_id":13,"server_filename":"课程.pdf","size":456,"isdir":0}]}""";
        var handler = new ScriptedHandler(Json(token), Html(html), Json(root), Json(children),
            Json(token), Html(html), Json(root), Json(children),
            Json("""{"errno":0,"extra":{"list":[{"to_fs_id":1003,"server_filename":"课程.pdf"}]}}"""));
        var client = new BaiduWebApiClient(handler);
        var share = new ShareReference("1share","https://pan.baidu.com/s/1share");
        var rules = new FileExclusionRules(Extensions: "url");
        var preview = await client.PreviewFilesAsync(Session(), share, rules, default);
        Assert.True(preview.Flattened);
        Assert.Equal(123, preview.SkippedBytes);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath == "/share/transfer");
        var result = await client.SaveWholeShareAsync(Session(), share with { Filter = new(rules, preview.Digest) },
            new RemoteDirectory("/测试目录", new RemotePath("/测试目录")), DuplicatePolicy.Rename, default);
        Assert.True(result.IsSuccess);
        Assert.Contains("fsidlist=%5B13%5D", Assert.Single(handler.Requests, r => r.Uri.AbsolutePath == "/share/transfer").Body);
    }

    [Fact]
    public async Task FileExclusion_ReadsAllPagesEvenWhenTheFirstPageIsShort()
    {
        var handler = new ScriptedHandler(Json("""{"errno":0,"result":{"bdstoken":"test"}}"""),
            Html("""<script>window.yunData={"shareid":42,"share_uk":88,"file_list":{"list":[{"fs_id":11,"server_filename":"a.txt","isdir":0}]}};</script>"""),
            Json("""{"errno":0,"has_more":true,"list":[{"fs_id":11,"server_filename":"a.txt","size":9,"isdir":0}]}"""),
            Json("""{"errno":0,"has_more":false,"list":[{"fs_id":12,"server_filename":"b.url","size":10,"isdir":0}]}"""));
        var result = await new BaiduWebApiClient(handler).PreviewFilesAsync(Session(),
            new("1share","https://pan.baidu.com/s/1share"), new(Extensions: "url"), default);
        Assert.Equal(2, result.Rows.Count);
        Assert.True(result.Rows.Last().Skip);
        Assert.Contains("page=2", handler.Requests.Last().Uri.Query);
    }

    [Theory]
    [InlineData("""{"errno":0,"total":3,"list":[{"fs_id":11,"server_filename":"a.txt","size":9,"isdir":0}]}""")]
    [InlineData("""{"errno":0,"list":[{"fs_id":11,"server_filename":"a.txt","isdir":0}]}""")]
    [InlineData("""{"errno":0,"list":[{"fs_id":11,"server_filename":"a.txt","isdir":1}]}""")]
    [InlineData("""{"errno":0,"list":[]}""")]
    public async Task FileExclusion_CannotApproveIncompleteDirectory(string response)
    {
        var handler = new ScriptedHandler(Json("""{"errno":0,"result":{"bdstoken":"test"}}"""),
            Html("""<script>window.yunData={"shareid":42,"share_uk":88,"file_list":{"list":[{"fs_id":11,"server_filename":"a.txt","isdir":0}]}};</script>"""),
            Json(response));
        await Assert.ThrowsAsync<InvalidDataException>(() => new BaiduWebApiClient(handler).PreviewFilesAsync(
            Session(), new("1share","https://pan.baidu.com/s/1share"), new(Extensions: "url"), default));
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath == "/share/transfer");
    }

    [Fact]
    public async Task FileExclusion_AllMatchedNoSubmissionEvenWithCorrectDigest()
    {
        const string token = """{"errno":0,"result":{"bdstoken":"test"}}""";
        const string html = """<script>window.yunData={"shareid":42,"share_uk":88,"file_list":{"list":[{"fs_id":11,"server_filename":"a.txt","isdir":0}]}};</script>""";
        const string list = """{"errno":0,"list":[{"fs_id":11,"server_filename":"a.txt","size":9,"isdir":0}]}""";
        var handler = new ScriptedHandler(Json(token), Html(html), Json(list), Json(token), Html(html), Json(list));
        var client = new BaiduWebApiClient(handler);
        var reference = new ShareReference("1share","https://pan.baidu.com/s/1share");
        var rules = new FileExclusionRules(Extensions: "txt");
        var preview = await client.PreviewFilesAsync(Session(), reference, rules, default);
        Assert.True(Assert.Single(preview.Rows).Skip);
        var result = await client.SaveWholeShareAsync(Session(), reference with { Filter = new(rules, preview.Digest) },
            new RemoteDirectory("/test", new RemotePath("/test")), DuplicatePolicy.Rename, default);
        Assert.Equal(BaiduErrorKind.FileSelectionChanged, result.ErrorKind);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath == "/share/transfer");
    }

    [Fact]
    public async Task FileExclusion_ChangedOrEmptySelectionNeverWrites()
    {
        var handler = new ScriptedHandler(Json("""{"errno":0,"result":{"bdstoken":"test"}}"""),
            Html("""<script>window.yunData={"shareid":42,"share_uk":88,"file_list":{"list":[{"fs_id":11,"server_filename":"a.txt","isdir":0}]}};</script>"""),
            Json("""{"errno":0,"list":[{"fs_id":11,"server_filename":"a.txt","size":9,"isdir":0}]}"""));
        var client = new BaiduWebApiClient(handler);
        var share = new ShareReference("1share","https://pan.baidu.com/s/1share")
            { Filter = new(new FileExclusionRules(Extensions: "exe"), "stale") };
        var result = await client.SaveWholeShareAsync(Session(), share,
            new RemoteDirectory("/测试目录", new RemotePath("/测试目录")), DuplicatePolicy.Rename, default);
        Assert.False(result.IsSuccess);
        Assert.Equal(SubmissionAcceptance.DefinitelyNotAccepted, result.SubmissionAcceptance);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath == "/share/transfer");
    }

    [Fact]
    public async Task SaveWholeShare_VerifiesCodeTransfersEveryRootItemAndReturnsExactIds()
    {
        var handler = new ScriptedHandler(
            Json("{\"errno\":0,\"result\":{\"bdstoken\":\"token-1\"}}"),
            Json("{\"errno\":0,\"randsk\":\"secret-key\"}"),
            Html("<script>window.yunData={\"shareid\":42,\"share_uk\":88,\"file_list\":{\"list\":[{\"fs_id\":11,\"server_filename\":\"game.apk\",\"size\":123,\"isdir\":0},{\"fs_id\":12,\"server_filename\":\"readme.txt\",\"size\":7,\"isdir\":0}]}};</script>"),
            Json("{\"errno\":0,\"request_id\":\"req-1\",\"extra\":{\"list\":[{\"to_fs_id\":9001,\"server_filename\":\"game.apk\"},{\"to_fs_id\":9002,\"server_filename\":\"readme.txt\"}]}}"));
        var client = new BaiduWebApiClient(handler, TimeProvider.System);

        var result = await client.SaveWholeShareAsync(
            Session(),
            new ShareReference("1rf-nQSX7pDPwTOe8WCi_7g", "https://pan.baidu.com/s/1rf-nQSX7pDPwTOe8WCi_7g", "1111"),
            new RemoteDirectory("/测试目录", new RemotePath("/测试目录")),
            DuplicatePolicy.Rename,
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("req-1", result.Value!.AdapterRequestId);
        Assert.Equal(["9001", "9002"], result.Value.RemoteItemIds);
        Assert.Equal(["game.apk", "readme.txt"], result.Value.ExactRemoteItems!.Items.Select(item => item.DisplayedTopLevelName));

        Assert.Collection(handler.Requests,
            request => Assert.Equal("/api/gettemplatevariable", request.Uri.AbsolutePath),
            request =>
            {
                Assert.Equal("/share/verify", request.Uri.AbsolutePath);
                Assert.Contains("surl=rf-nQSX7pDPwTOe8WCi_7g", request.Uri.Query, StringComparison.Ordinal);
                Assert.Contains("pwd=1111", request.Body, StringComparison.Ordinal);
            },
            request =>
            {
                Assert.Equal("/s/1rf-nQSX7pDPwTOe8WCi_7g", request.Uri.AbsolutePath);
                Assert.Contains("BDCLND=secret-key", request.Cookie, StringComparison.Ordinal);
            },
            request =>
            {
                Assert.Equal("/share/transfer", request.Uri.AbsolutePath);
                Assert.Contains("fsidlist=%5B11%2C12%5D", request.Body, StringComparison.Ordinal);
                Assert.Contains("path=%2F%E6%B5%8B%E8%AF%95%E7%9B%AE%E5%BD%95", request.Body, StringComparison.Ordinal);
            });
    }

    [Fact]
    public async Task CreatePermanentShare_UsesExactTransferredIdsAndReturnsObservedSettings()
    {
        var handler = new ScriptedHandler(
            Json("{\"errno\":0,\"result\":{\"bdstoken\":\"token-1\"}}"),
            Json("{\"errno\":0,\"request_id\":\"req-share\",\"shareid\":\"share-9\",\"link\":\"https://pan.baidu.com/s/1share9\",\"pwd\":\"a1b2\"}"));
        var client = new BaiduWebApiClient(handler, TimeProvider.System);
        var request = new PermanentShareRequest(new RemoteItemIdentitySet(
        [
            new RemoteItemIdentity("9001", "game.apk"),
            new RemoteItemIdentity("9002", "readme.txt"),
        ]), "a1b2");

        var result = await client.CreatePermanentShareAsync(Session(), request, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value!.IsFinalAcceptance);
        Assert.Equal("https://pan.baidu.com/s/1share9", result.Value.ShareUrl);
        Assert.Equal("a1b2", result.Value.ExtractionCode);
        var submit = Assert.Single(handler.Requests, item => item.Uri.AbsolutePath == "/share/set");
        Assert.Contains("period=0", submit.Body, StringComparison.Ordinal);
        Assert.Contains("fid_list=%5B9001%2C9002%5D", submit.Body, StringComparison.Ordinal);
        Assert.Contains("pwd=a1b2", submit.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerificationChallenge_IsReturnedAsVerificationRequiredWithoutLeakingPayload()
    {
        var handler = new ScriptedHandler(
            Json("{\"errno\":0,\"result\":{\"bdstoken\":\"token-1\"}}"),
            Json("{\"errno\":-62,\"vcode_str\":\"private-captcha-token\"}"));
        var client = new BaiduWebApiClient(handler, TimeProvider.System);

        var result = await client.InspectShareAsync(
            Session(),
            new ShareReference("1share", "https://pan.baidu.com/s/1share", "1111"),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(BaiduErrorKind.VerificationRequired, result.ErrorKind);
        Assert.DoesNotContain("private-captcha-token", result.SafeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AmbiguousTransferTransportFailure_IsRetriedOnceThenReturnsExactSuccess()
    {
        var handler = new FlakyTransferHandler(failEveryTransfer: false);
        var client = new BaiduWebApiClient(handler, TimeProvider.System);

        var result = await client.SaveWholeShareAsync(
            Session(),
            new ShareReference("1share", "https://pan.baidu.com/s/1share"),
            new RemoteDirectory("/target", new RemotePath("/target")),
            DuplicatePolicy.Rename,
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, handler.TransferCalls);
        Assert.Equal("9001", Assert.Single(result.Value!.RemoteItemIds));
    }

    [Fact]
    public async Task TransferFailureAfterRetry_IsFinalFailureInsteadOfPendingConfirmation()
    {
        var handler = new FlakyTransferHandler(failEveryTransfer: true);
        var client = new BaiduWebApiClient(handler, TimeProvider.System);

        var result = await client.SaveWholeShareAsync(
            Session(),
            new ShareReference("1share", "https://pan.baidu.com/s/1share"),
            new RemoteDirectory("/target", new RemotePath("/target")),
            DuplicatePolicy.Rename,
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(2, handler.TransferCalls);
        Assert.Equal(BaiduErrorKind.TransientService, result.ErrorKind);
        Assert.Equal(SubmissionAcceptance.DefinitelyNotAccepted, result.SubmissionAcceptance);
    }

    [Fact]
    public async Task ShareTransportFailureAfterPost_PreservesUnknownAcceptance()
    {
        var handler = new ShareFailureHandler();
        var client = new BaiduWebApiClient(handler, TimeProvider.System);
        var request = new PermanentShareRequest(new RemoteItemIdentitySet(
            [new RemoteItemIdentity("9001", "game.apk")]));

        var result = await client.CreatePermanentShareAsync(Session(), request, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(BaiduErrorKind.TransientService, result.ErrorKind);
        Assert.Equal(SubmissionAcceptance.Unknown, result.SubmissionAcceptance);
    }

    [Theory]
    [InlineData("{\"errno\":0}", SubmissionAcceptance.Unknown)]
    [InlineData("{}", SubmissionAcceptance.Unknown)]
    [InlineData("{\"errno\":-8}", SubmissionAcceptance.DefinitelyNotAccepted)]
    [InlineData("{\"errno\":-6}", SubmissionAcceptance.DefinitelyNotAccepted)]
    public async Task ShareAcceptanceRequiresEvidenceAfterPost(string body, SubmissionAcceptance acceptance)
    {
        var handler = new ScriptedHandler(
            Json("{\"errno\":0,\"result\":{\"bdstoken\":\"token-1\"}}"), Json(body));
        var adapter = new LiveBaiduShareAdapter(new BaiduWebApiClient(handler, TimeProvider.System));
        Assert.False(adapter.SupportsShareResultLookup);
        var request = new PermanentShareRequest(new RemoteItemIdentitySet([new("9001", "test")]));
        var result = await adapter.CreatePermanentShareAsync(Session(), request, CancellationToken.None);
        Assert.False(result.IsSuccess);
        Assert.Equal(acceptance, result.SubmissionAcceptance);
    }

    [Fact]
    public async Task InspectShare_FallsBackToEmbeddedPageFieldsWhenYunDataMarkerChanges()
    {
        var handler = new ScriptedHandler(
            Json("{\"errno\":0,\"result\":{\"bdstoken\":\"token-1\"}}"),
            Html("<script>var context={\"shareid\":42,\"share_uk\":\"88\"};var files=[{\"fs_id\":11,\"server_filename\":\"game.apk\",\"size\":123},{\"fs_id\":12,\"server_filename\":\"readme.txt\",\"size\":7}];</script>"));
        var client = new BaiduWebApiClient(handler, TimeProvider.System);

        var result = await client.InspectShareAsync(
            Session(),
            new ShareReference("1share", "https://pan.baidu.com/s/1share"),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Value!.ItemCount);
        Assert.Equal(130, result.Value.TotalBytes);
    }

    [Fact]
    public async Task ConfirmExactTransfer_UsesSourceNamesAndSubmitWindowToRecoverRenamedItems()
    {
        var now = new DateTimeOffset(2026, 9, 1, 9, 20, 0, TimeSpan.Zero);
        var created = now.AddMinutes(-1).ToUnixTimeSeconds();
        var old = now.AddDays(-1).ToUnixTimeSeconds();
        var handler = new ScriptedHandler(
            Json("{\"errno\":0,\"result\":{\"bdstoken\":\"token-1\"}}"),
            Json("{\"errno\":0,\"randsk\":\"secret-key\"}"),
            Html("<script>window.yunData={\"shareid\":42,\"share_uk\":88,\"file_list\":{\"list\":[{\"fs_id\":11,\"server_filename\":\"game.apk\",\"size\":123,\"isdir\":0}]}};</script>"),
            Json($$"""{"errno":0,"list":[{"fs_id":8001,"server_filename":"game.apk","path":"/测试目录/game.apk","isdir":0,"server_ctime":{{old}},"local_ctime":{{old}}},{"fs_id":9001,"server_filename":"game(1).apk","path":"/测试目录/game(1).apk","isdir":0,"server_ctime":{{old}},"local_ctime":{{created}}}]}"""));
        var client = new BaiduWebApiClient(handler, new FixedTimeProvider(now));
        var query = new TransferConfirmationQuery(
            "1share",
            new RemotePath("/测试目录"),
            "outer-fingerprint",
            "operation-fingerprint",
            now.AddMinutes(-2),
            now.AddMinutes(8));

        var result = await client.ConfirmExactTransferAsync(
            Session(),
            new ShareReference("1share", "https://pan.baidu.com/s/1share", "1111"),
            query,
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(TransferConfirmationState.ExactPresent, result.Value!.State);
        var item = Assert.Single(result.Value.RemoteItems!.Items);
        Assert.Equal("9001", item.ExactId);
        Assert.Equal("game(1).apk", item.DisplayedTopLevelName);
    }

    [Fact]
    public async Task ConfirmExactTransfer_UsesUniqueNameWhenBaiduPreservesSourceTimestamps()
    {
        var now = new DateTimeOffset(2026, 9, 1, 9, 20, 0, TimeSpan.Zero);
        var preserved = now.AddYears(-1).ToUnixTimeSeconds();
        var handler = new ScriptedHandler(
            Json("{\"errno\":0,\"result\":{\"bdstoken\":\"token-1\"}}"),
            Html("<script>window.yunData={\"shareid\":42,\"share_uk\":88,\"file_list\":{\"list\":[{\"fs_id\":11,\"server_filename\":\"game.apk\",\"size\":123,\"isdir\":0}]}};</script>"),
            Json($$"""{"errno":0,"list":[{"fs_id":9001,"server_filename":"game.apk","path":"/target/game.apk","isdir":0,"server_ctime":{{preserved}},"local_ctime":{{preserved}}}]}"""));
        var client = new BaiduWebApiClient(handler, new FixedTimeProvider(now));
        var query = new TransferConfirmationQuery(
            "1share", new RemotePath("/target"), "outer", "operation",
            now.AddMinutes(-2), now.AddMinutes(8));

        var result = await client.ConfirmExactTransferAsync(
            Session(), new ShareReference("1share", "https://pan.baidu.com/s/1share"), query, default);

        Assert.True(result.IsSuccess);
        Assert.Equal(TransferConfirmationState.ExactPresent, result.Value!.State);
        Assert.Equal("9001", Assert.Single(result.Value.RemoteItems!.Items).ExactId);
    }

    [Fact]
    public async Task ConfirmExactTransfer_DoesNotGuessAmongMultipleOldNameMatches()
    {
        var now = new DateTimeOffset(2026, 9, 1, 9, 20, 0, TimeSpan.Zero);
        var preserved = now.AddYears(-1).ToUnixTimeSeconds();
        var handler = new ScriptedHandler(
            Json("{\"errno\":0,\"result\":{\"bdstoken\":\"token-1\"}}"),
            Html("<script>window.yunData={\"shareid\":42,\"share_uk\":88,\"file_list\":{\"list\":[{\"fs_id\":11,\"server_filename\":\"game.apk\",\"size\":123,\"isdir\":0}]}};</script>"),
            Json($$"""{"errno":0,"list":[{"fs_id":9001,"server_filename":"game.apk","path":"/target/game.apk","isdir":0,"server_ctime":{{preserved}},"local_ctime":{{preserved}}},{"fs_id":9002,"server_filename":"game(1).apk","path":"/target/game(1).apk","isdir":0,"server_ctime":{{preserved}},"local_ctime":{{preserved}}}]}"""));
        var client = new BaiduWebApiClient(handler, new FixedTimeProvider(now));
        var query = new TransferConfirmationQuery(
            "1share", new RemotePath("/target"), "outer", "operation",
            now.AddMinutes(-2), now.AddMinutes(8));

        var result = await client.ConfirmExactTransferAsync(
            Session(), new ShareReference("1share", "https://pan.baidu.com/s/1share"), query, default);

        Assert.True(result.IsSuccess);
        Assert.Equal(TransferConfirmationState.Ambiguous, result.Value!.State);
    }

    private static AccountSession Session() => new(
        Guid.NewGuid(), "123",
        [new SessionCookie("BDUSS", "secret", ".baidu.com", "/", null, true, true)],
        DateTimeOffset.UtcNow);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(value, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Html(string value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(value, Encoding.UTF8, "text/html"),
    };

    private sealed class ScriptedHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> responses = new(responses);

        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new(
                request.RequestUri!,
                body,
                request.Headers.TryGetValues("Cookie", out var values) ? values.Single() : string.Empty));
            if (responses.Count == 0) throw new InvalidOperationException("Unexpected request.");
            return responses.Dequeue();
        }
    }

    private sealed record CapturedRequest(Uri Uri, string Body, string Cookie);

    private sealed class FlakyTransferHandler(bool failEveryTransfer) : HttpMessageHandler
    {
        public int TransferCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/gettemplatevariable")
                return Task.FromResult(Json("{\"errno\":0,\"result\":{\"bdstoken\":\"token-1\"}}"));
            if (path == "/s/1share")
                return Task.FromResult(Html("<script>window.yunData={\"shareid\":42,\"share_uk\":88,\"file_list\":{\"list\":[{\"fs_id\":11,\"server_filename\":\"game.apk\",\"size\":123,\"isdir\":0}]}};</script>"));
            if (path == "/share/transfer")
            {
                TransferCalls++;
                if (failEveryTransfer || TransferCalls == 1)
                    throw new HttpRequestException("synthetic transport failure");
                return Task.FromResult(Json("{\"errno\":0,\"request_id\":\"req-2\",\"extra\":{\"list\":[{\"to_fs_id\":9001,\"server_filename\":\"game.apk\"}]}}"));
            }
            if (path == "/api/list")
                return Task.FromResult(Json("{\"errno\":0,\"list\":[]}"));
            throw new InvalidOperationException($"Unexpected request: {path}");
        }
    }

    private sealed class ShareFailureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            request.RequestUri!.AbsolutePath == "/api/gettemplatevariable"
                ? Task.FromResult(Json("{\"errno\":0,\"result\":{\"bdstoken\":\"token-1\"}}"))
                : throw new HttpRequestException("synthetic transport failure");
    }
}
