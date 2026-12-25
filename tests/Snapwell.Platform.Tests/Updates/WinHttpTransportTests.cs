using System.Net;
using System.Net.Sockets;
using Snapwell.Platform.Updates;

namespace Snapwell.Platform.Tests.Updates;

/// <summary>外部に接続せず、実際の winhttp.dll の拒否、取り消し、後始末を確かめる。</summary>
public sealed class WinHttpTransportTests
{
    private const string Unused = "https://127.0.0.1:1/";

    /// <summary>HTTPS 以外は接続する前に拒否する。</summary>
    [Theory]
    [InlineData("http://127.0.0.1/")]
    [InlineData("ftp://127.0.0.1/")]
    [InlineData("relative/path")]
    public async Task RejectsNonHttps(string url)
    {
        using var transport = new WinHttpTransport();
        var exception = await Assert.ThrowsAsync<UpdateHttpException>(
            () => transport.SendAsync(new Uri(url, UriKind.RelativeOrAbsolute), "Snapwell/1.0.0", default));
        Assert.Equal(UpdateFetchFailure.InsecureRedirect, exception.Failure);
    }

    /// <summary>取り消し済みなら接続しない。</summary>
    [Fact]
    public async Task HonoursCancelledToken()
    {
        using var transport = new WinHttpTransport();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => transport.SendAsync(new Uri(Unused), "Snapwell/1.0.0", new CancellationToken(canceled: true)));
    }

    /// <summary>二回の Dispose は安全で、破棄後は送らない。</summary>
    [Fact]
    public async Task AllowsDoubleDispose()
    {
        var transport = new WinHttpTransport();
        transport.Dispose();
        transport.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => transport.SendAsync(new Uri(Unused), "Snapwell/1.0.0", default));
    }

    /// <summary>応答のない相手を待っている間でも、取り消しと破棄で中断できる。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortsPendingRequest(bool dispose)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var uri = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        using var stop = new CancellationTokenSource();
        using var transport = new WinHttpTransport();
        var pending = transport.SendAsync(uri, "Snapwell/1.0.0", stop.Token);
        // TLS の開始を受け取った後は何も返さない。
        using var client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var received = await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, received);
        Assert.False(pending.IsCompleted);
        if (dispose) { transport.Dispose(); }
        else { stop.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>TLS を始められない相手は、通信エラーとして返す。</summary>
    [Fact]
    public async Task ReportsHandshakeFailureAsNetworkError()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var uri = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        using var stop = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            // WinHTTP が接続し直しても、そのたびに TLS でない応答を返して閉じる。
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                var stream = client.GetStream();
                _ = await stream.ReadAsync(new byte[4096], stop.Token);
                await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\n\r\n"u8.ToArray(), stop.Token);
            }
        });
        using var transport = new WinHttpTransport();
        var exception = await Assert.ThrowsAsync<UpdateHttpException>(
            () => transport.SendAsync(uri, "Snapwell/1.0.0", default).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(UpdateFetchFailure.NetworkError, exception.Failure);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => server);
    }
}
