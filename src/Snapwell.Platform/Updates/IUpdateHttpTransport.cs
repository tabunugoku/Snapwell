using System.Net;

namespace Snapwell.Platform.Updates;

/// <summary>更新の通信の境界。GET を一回だけ送り、リダイレクトは追わずに応答を返す。</summary>
internal interface IUpdateHttpTransport : IDisposable
{
    /// <summary>応答ヘッダーまで受け取る。認証と Cookie は使わない。Dispose は進行中の取得も取り消す。</summary>
    Task<UpdateHttpResponse> SendAsync(Uri uri, string userAgent, CancellationToken cancellationToken);
}

/// <summary>一回の GET の応答。本文の通信資源を所有する。</summary>
internal sealed class UpdateHttpResponse(HttpStatusCode statusCode, Uri? location, long? contentLength,
    Stream content) : IDisposable
{
    internal HttpStatusCode StatusCode { get; } = statusCode;
    internal Uri? Location { get; } = location;
    internal long? ContentLength { get; } = contentLength;
    internal Stream Content { get; } = content;

    /// <summary>本文のストリームと通信資源を解放する。</summary>
    public void Dispose() => Content.Dispose();
}
