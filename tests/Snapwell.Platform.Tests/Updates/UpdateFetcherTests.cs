using System.Net;
using System.Text;
using Snapwell.Core.Settings;
using Snapwell.Core.Updates;
using Snapwell.Platform.Updates;
using static Snapwell.Platform.Tests.Updates.FakeUpdateTransport;

namespace Snapwell.Platform.Tests.Updates;

/// <summary>実際に通信せず、取得の上限と送信内容を検証する。</summary>
public sealed class UpdateFetcherTests
{
    /// <summary>ビルドのメタデータ (+ 以降の SHA) は User-Agent に含めない。</summary>
    [Fact]
    public async Task UserAgentOmitsBuildMetadata()
    {
        string? userAgent = null;
        using var fetcher = Create("1.2.3+353f59a", (_, agent, _) =>
        {
            userAgent = agent;
            return Task.FromResult(Status(HttpStatusCode.NotFound));
        });
        await fetcher.FetchAsync(CancellationToken.None);
        Assert.Equal("Snapwell/1.2.3", userAgent);
    }

    /// <summary>二つの GET を版だけの User-Agent で送る。</summary>
    [Fact]
    public async Task FetchesBothFilesWithUserAgent()
    {
        var requests = new List<Uri>();
        using var fetcher = Create("1.2.3", (uri, userAgent, _) =>
        {
            Assert.Equal("Snapwell/1.2.3", userAgent);
            requests.Add(uri);
            return Task.FromResult(Ok([1, 2]));
        });
        var result = await fetcher.FetchAsync(default);
        Assert.True(result.IsSuccess);
        Assert.Equal(new byte[] { 1, 2 }, result.Manifest);
        Assert.Equal(new byte[] { 1, 2 }, result.Signature);
        Assert.Equal(new[] { UpdateEndpoints.Manifest, UpdateEndpoints.Signature }, requests);
    }

    /// <summary>HTTP の失敗と HTTPS からの降格を分類する。</summary>
    [Theory]
    [InlineData(false, UpdateFetchFailure.HttpStatus)]
    [InlineData(true, UpdateFetchFailure.InsecureRedirect)]
    public async Task RejectsStatusAndDowngrade(bool redirect, UpdateFetchFailure expected)
    {
        var calls = 0;
        using var fetcher = Create("1.2.3", (_, _, _) =>
        {
            calls++;
            return Task.FromResult(Status(redirect ? HttpStatusCode.Redirect : HttpStatusCode.NotFound,
                "http://example.com/latest.json"));
        });
        Assert.Equal(expected, (await fetcher.FetchAsync(default)).Failure);
        Assert.Equal(1, calls);
    }

    /// <summary>取得先と署名のどちらも、GitHub の配布先以外と 443 以外のポートには GET を送らない。</summary>
    [Theory]
    [InlineData(false, "https://example.com/latest.json")]
    [InlineData(false, "https://github.com.example.com/latest.json")]
    [InlineData(false, "https://github.com:8443/latest.json")]
    [InlineData(false, "https://release-assets.githubusercontent.com:444/latest.json")]
    [InlineData(true, "https://example.com/latest.json.sig")]
    [InlineData(true, "https://github.com.example.com/latest.json.sig")]
    [InlineData(true, "https://github.com:8443/latest.json.sig")]
    [InlineData(true, "https://release-assets.githubusercontent.com:444/latest.json.sig")]
    public async Task RejectsRedirectOutsideReleaseHosts(bool signature, string location)
    {
        var requests = new List<Uri>();
        using var fetcher = Create("1.2.3", (uri, _, _) =>
        {
            requests.Add(uri);
            return Task.FromResult(signature && requests.Count == 1
                ? Ok([1]) : Status(HttpStatusCode.Redirect, location));
        });
        Assert.Equal(UpdateFetchFailure.InsecureRedirect, (await fetcher.FetchAsync(default)).Failure);
        Uri[] expected = signature
            ? [UpdateEndpoints.Manifest, UpdateEndpoints.Signature] : [UpdateEndpoints.Manifest];
        Assert.Equal(expected, requests);
    }

    /// <summary>GitHub の配布先への転送はたどる。</summary>
    [Theory]
    [InlineData("https://github.com/asset")]
    [InlineData("https://objects.githubusercontent.com/asset")]
    [InlineData("https://release-assets.githubusercontent.com/asset?sig=a%2Bb")]
    public async Task FollowsRedirectToReleaseHosts(string location)
    {
        var requests = new List<Uri>();
        using var fetcher = Create("1.2.3", (uri, _, _) =>
        {
            requests.Add(uri);
            return Task.FromResult(requests.Count % 2 == 1
                ? Status(HttpStatusCode.Redirect, location) : Ok([1]));
        });
        Assert.True((await fetcher.FetchAsync(default)).IsSuccess);
        Assert.Equal(new[] { UpdateEndpoints.Manifest, new Uri(location),
            UpdateEndpoints.Signature, new Uri(location) }, requests);
    }

    /// <summary>HTTP の状態を保ち、429 と 5xx だけを一時的な失敗として返す。</summary>
    [Theory]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(410, false)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(599, true)]
    public async Task HttpFailurePreservesRetryClassification(int status, bool transient)
    {
        using var fetcher = Create("1.2.3", (_, _, _) =>
            Task.FromResult(Status((HttpStatusCode)status)));
        var result = await fetcher.FetchAsync(default);
        Assert.Equal(UpdateFetchFailure.HttpStatus, result.Failure);
        Assert.Equal((HttpStatusCode)status, result.StatusCode);
        Assert.Equal(transient, result.IsTransient);
    }

    /// <summary>公開の切り替わりから回復するときも、上限四回の GET だけで検証する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicationRaceRefetchesBothFiles(bool recovered)
    {
        var keys = ManifestSignature.GenerateKeyPair();
        var oldManifest = Encoding.UTF8.GetBytes("""
            {"version":"1.2.0","publishedAt":"2026-10-23T00:00:00Z",
            "releaseNotesUrl":"https://example.com/notes","files":{"win-arm64":{"url":"https://github.com/app.zip",
            "sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","size":123}}}
            """);
        var newManifest = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(oldManifest).Replace("1.2.0", "1.3.0"));
        var oldSignature = ManifestSignature.Sign(oldManifest, keys.PrivateKeyPkcs8Base64);
        var newSignature = ManifestSignature.Sign(newManifest, keys.PrivateKeyPkcs8Base64);
        var requests = new List<Uri>();
        using var fetcher = Create("1.0.0", (uri, userAgent, _) =>
        {
            Assert.Equal("Snapwell/1.0.0", userAgent);
            requests.Add(uri);
            var bytes = requests.Count switch
            {
                1 => oldManifest,
                2 => newSignature,
                3 => newManifest,
                4 => recovered ? newSignature : oldSignature,
                _ => throw new InvalidOperationException("Unexpected extra GET."),
            };
            return Task.FromResult(Ok(bytes));
        });
        var store = new Store();
        var result = await new UpdateChecker(fetcher, store, "1.0.0", keys.PublicKeySpkiBase64,
            UpdateOsArchitecture.Arm64).CheckAsync(default);
        Assert.Equal(new[] { UpdateEndpoints.Manifest, UpdateEndpoints.Signature,
            UpdateEndpoints.Manifest, UpdateEndpoints.Signature }, requests);
        Assert.Equal(recovered ? UpdateCheckOutcome.Available : UpdateCheckOutcome.Failed, result.Outcome);
        Assert.Equal(recovered ? "1.3.0" : null, result.Offer?.Manifest.Version.ToString());
        if (!recovered) { Assert.Equal(new DeviceState(), store.Value); }
    }

    /// <summary>Content-Length がない本文にも上限を適用する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundsManifestAndSignatureStreams(bool signature)
    {
        var calls = 0;
        using var fetcher = Create("1.2.3", (_, _, _) =>
        {
            var size = signature && calls++ == 0 ? 1 : signature ? 1025 : 65537;
            return Task.FromResult(Ok(new MemoryStream(new byte[size])));
        });
        Assert.Equal(UpdateFetchFailure.TooLarge, (await fetcher.FetchAsync(default)).Failure);
    }

    /// <summary>Content-Length が上限を超える応答は本文を読まずに拒否する。</summary>
    [Fact]
    public async Task RejectsOversizedContentLength()
    {
        var body = new MemoryStream(new byte[1]);
        using var fetcher = Create("1.2.3", (_, _, _) => Task.FromResult(Ok(body, 65537)));
        Assert.Equal(UpdateFetchFailure.TooLarge, (await fetcher.FetchAsync(default)).Failure);
    }

    /// <summary>接続の失敗は再試行できる通信エラーにする。</summary>
    [Fact]
    public async Task ClassifiesConnectionFailureAsTransient()
    {
        using var fetcher = Create("1.2.3", (_, _, _) =>
            throw new UpdateHttpException(UpdateFetchFailure.NetworkError, "Connection failed."));
        var result = await fetcher.FetchAsync(default);
        Assert.Equal(UpdateFetchFailure.NetworkError, result.Failure);
        Assert.True(result.IsTransient);
    }

    /// <summary>取得器の破棄は通信の境界も破棄する。</summary>
    [Fact]
    public void DisposesTransport()
    {
        var transport = new FakeUpdateTransport((_, _, _) => Task.FromResult(Ok([1])));
        new UpdateFetcher("1.0.0", transport).Dispose();
        Assert.True(transport.Disposed);
    }

    /// <summary>タイムアウトと利用者による取り消しを例外にしない。</summary>
    [Fact]
    public async Task HandlesTimeoutAndCancellation()
    {
        using var timeout = Create("1.2.3", (_, _, _) => throw new TaskCanceledException());
        Assert.Equal(UpdateFetchFailure.Timeout, (await timeout.FetchAsync(default)).Failure);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = Create("1.2.3", async (_, _, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Status(HttpStatusCode.OK);
        });
        using var stop = new CancellationTokenSource();
        var pending = cancelled.FetchAsync(stop.Token);
        await entered.Task;
        stop.Cancel();
        Assert.False((await pending).IsSuccess);
    }

    private static UpdateFetcher Create(string version,
        Func<Uri, string, CancellationToken, Task<UpdateHttpResponse>> send) =>
        new(version, new FakeUpdateTransport(send));

    private sealed class Store : ISettingsStore<DeviceState>
    {
        internal DeviceState Value = new();
        public SettingsLoadResult<DeviceState> Load() => new(Value);
        public SettingsLoadResult<DeviceState>? TryReload() => Load();
        public void Save(DeviceState value) => Value = value;
    }
}
