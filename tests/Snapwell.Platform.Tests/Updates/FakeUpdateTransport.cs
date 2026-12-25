using System.Net;
using Snapwell.Platform.Updates;

namespace Snapwell.Platform.Tests.Updates;

/// <summary>通信せず、要求を記録して指定の応答を返す。</summary>
internal sealed class FakeUpdateTransport(
    Func<Uri, string, CancellationToken, Task<UpdateHttpResponse>> send) : IUpdateHttpTransport
{
    internal bool Disposed { get; private set; }

    public Task<UpdateHttpResponse> SendAsync(Uri uri, string userAgent, CancellationToken cancellationToken) =>
        send(uri, userAgent, cancellationToken);

    public void Dispose() => Disposed = true;

    /// <summary>Content-Length のある 200 の応答。</summary>
    internal static UpdateHttpResponse Ok(byte[] bytes) =>
        new(HttpStatusCode.OK, null, bytes.Length, new MemoryStream(bytes));

    /// <summary>Content-Length を指定できる 200 の応答。省略すると長さ不明になる。</summary>
    internal static UpdateHttpResponse Ok(Stream content, long? contentLength = null) =>
        new(HttpStatusCode.OK, null, contentLength, content);

    internal static UpdateHttpResponse Status(HttpStatusCode status, string? location = null) =>
        new(status, location is null ? null : new Uri(location, UriKind.RelativeOrAbsolute), null, Stream.Null);
}
