using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Snapwell.Platform.Updates;

/// <summary>winhttp.dll で HTTPS の GET を送る。システムのプロキシ設定を使う。</summary>
/// <remarks>
/// 同期モードのハンドルは別スレッドから閉じられないため、非同期モードを使う。
/// 取り消しは要求ハンドルを閉じて伝える。プロキシ環境での動作は実機未確認。
/// </remarks>
internal sealed partial class WinHttpTransport : IUpdateHttpTransport
{
    // winhttp.h の定数。
    private const uint AccessTypeAutomaticProxy = 4;
    private const uint FlagAsync = 0x10000000;
    private const uint FlagSecure = 0x00800000;
    private const uint OptionContextValue = 45;
    private const uint OptionDisableFeature = 63;
    private const uint OptionAutologonPolicy = 77;
    private const uint OptionSecureProtocols = 84;
    private const uint OptionRedirectPolicy = 88;
    private const uint RedirectPolicyNever = 0;
    private const uint DisableCookies = 0x1;
    private const uint DisableAuthentication = 0x4;
    private const uint AutologonSecurityHigh = 2;
    private const uint ProtocolTls12 = 0x00000800;
    private const uint ProtocolTls13 = 0x00002000;
    private const uint QueryContentLength = 5;
    private const uint QueryStatusCode = 19;
    private const uint QueryLocation = 33;
    private const uint StatusHandleClosing = 0x00000800;
    private const uint StatusHeadersAvailable = 0x00020000;
    private const uint StatusDataAvailable = 0x00040000;
    private const uint StatusReadComplete = 0x00080000;
    private const uint StatusRequestError = 0x00200000;
    private const uint StatusSendRequestComplete = 0x00400000;
    private const uint CallbackFlags = StatusHandleClosing | StatusHeadersAvailable | StatusDataAvailable
        | StatusReadComplete | StatusRequestError | StatusSendRequestComplete;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorTimeout = 12002;
    private const int ErrorOperationCancelled = 12017;
    private const int ErrorHeaderNotFound = 12150;

    private readonly CancellationTokenSource _disposal = new();

    /// <summary>リダイレクト、Cookie、認証を無効にして送り、応答ヘッダーを受け取る。</summary>
    public async Task<UpdateHttpResponse> SendAsync(Uri uri, string userAgent, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposal.IsCancellationRequested, this);
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new UpdateHttpException(UpdateFetchFailure.InsecureRedirect, "Request requires HTTPS.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var request = new Request();
        try
        {
            request.Open(uri, userAgent);
            request.CloseWith(_disposal.Token);
            await request.RunAsync(static handle => WinHttpSendRequest(handle, 0, 0, 0, 0, 0, 0),
                nameof(WinHttpSendRequest), cancellationToken).ConfigureAwait(false);
            await request.RunAsync(static handle => WinHttpReceiveResponse(handle, 0),
                nameof(WinHttpReceiveResponse), cancellationToken).ConfigureAwait(false);

            var status = int.Parse(request.QueryHeader(QueryStatusCode)!, CultureInfo.InvariantCulture);
            var location = Uri.TryCreate(request.QueryHeader(QueryLocation), UriKind.RelativeOrAbsolute,
                out var target) ? target : null;
            long? length = long.TryParse(request.QueryHeader(QueryContentLength), NumberStyles.None,
                CultureInfo.InvariantCulture, out var bytes) ? bytes : null;
            return new((HttpStatusCode)status, location, length, new ResponseStream(request, length));
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    /// <summary>進行中の取得を取り消す。二回呼んでもよい。</summary>
    public void Dispose() => _disposal.Cancel();

    private static Exception Failure(int error, string operation) => error is ErrorTimeout or ErrorOperationCancelled
        // 呼び出し側は、利用者の取り消しでない OperationCanceledException を時間切れとして扱う。
        ? new OperationCanceledException($"{operation} timed out or was aborted (error {error}).")
        : new UpdateHttpException(UpdateFetchFailure.NetworkError, $"{operation} failed (error {error}).");

    /// <summary>一回の要求が使うハンドル一式と、完了待ちの操作。</summary>
    private sealed class Request : IDisposable
    {
        private readonly Lock _gate = new();
        private nint _session;
        private nint _connection;
        private nint _handle;
        private bool _closed;
        private TaskCompletionSource<int>? _pending;
        private CancellationTokenRegistration _disposal;

        // WinHTTP が非同期に書き込むため固定する。ハンドルが閉じ切るまで GCHandle がこの要求ごと保持する。
        internal byte[] Buffer { get; } = GC.AllocateUninitializedArray<byte>(65536, pinned: true);

        internal unsafe void Open(Uri uri, string userAgent)
        {
            _session = Check(WinHttpOpen(userAgent, AccessTypeAutomaticProxy, null, null, FlagAsync),
                nameof(WinHttpOpen));
            SetOption(_session, OptionSecureProtocols, ProtocolTls12 | ProtocolTls13);
            _connection = Check(WinHttpConnect(_session, uri.IdnHost, (ushort)uri.Port, 0), nameof(WinHttpConnect));
            _handle = Check(WinHttpOpenRequest(_connection, "GET", uri.PathAndQuery, null, null, 0, FlagSecure),
                nameof(WinHttpOpenRequest));
            SetOption(_handle, OptionRedirectPolicy, RedirectPolicyNever);
            SetOption(_handle, OptionDisableFeature, DisableCookies | DisableAuthentication);
            // 認証を無効にしたうえで、既定の資格情報を自動で送る条件も最も厳しくする。
            SetOption(_handle, OptionAutologonPolicy, AutologonSecurityHigh);

            if (WinHttpSetStatusCallback(_handle, &OnStatus, CallbackFlags, 0) == -1)
            {
                throw Failure(Marshal.GetLastPInvokeError(), nameof(WinHttpSetStatusCallback));
            }
            var self = GCHandle.Alloc(this);
            var context = GCHandle.ToIntPtr(self);
            if (!WinHttpSetOption(_handle, OptionContextValue, &context, (uint)sizeof(nint)))
            {
                var error = Marshal.GetLastPInvokeError();
                self.Free();
                throw Failure(error, nameof(WinHttpSetOption));
            }
        }

        internal void CloseWith(CancellationToken token) =>
            _disposal = token.Register(static state => ((Request)state!).Close(), this);

        internal async Task<int> RunAsync(Func<nint, bool> start, string operation,
            CancellationToken cancellationToken)
        {
            var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(static state => ((Request)state!).Close(), this);
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 閉じたハンドルはどの WinHTTP 関数にも渡せない。
                if (_closed) { throw new OperationCanceledException("Request was aborted."); }
                _pending = pending;
                if (!start(_handle)) { throw Failure(Marshal.GetLastPInvokeError(), operation); }
            }
            try
            {
                return await pending.Task.ConfigureAwait(false);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        internal unsafe string? QueryHeader(uint query)
        {
            lock (_gate)
            {
                if (_closed) { throw new OperationCanceledException("Request was aborted."); }
                uint size = 0;
                if (!WinHttpQueryHeaders(_handle, query, 0, null, &size, 0))
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == ErrorHeaderNotFound) { return null; }
                    if (error != ErrorInsufficientBuffer) { throw Failure(error, nameof(WinHttpQueryHeaders)); }
                }
                var value = new char[size / sizeof(char)];
                fixed (char* pointer = value)
                {
                    if (!WinHttpQueryHeaders(_handle, query, 0, pointer, &size, 0))
                    {
                        throw Failure(Marshal.GetLastPInvokeError(), nameof(WinHttpQueryHeaders));
                    }
                }
                // 成功時の size は終端の NUL を含まない。
                return new string(value, 0, (int)(size / sizeof(char)));
            }
        }

        private void Close()
        {
            lock (_gate)
            {
                if (_closed) { return; }
                _closed = true;
                if (_handle != 0) { WinHttpCloseHandle(_handle); }
            }
            // 完了の通知を待たずに、待っている側を解放する。
            _pending?.TrySetCanceled();
        }

        public void Dispose()
        {
            // Unregister 側はコールバックの完了を待つため、_gate の外で解除する。
            _disposal.Dispose();
            Close();
            var connection = Interlocked.Exchange(ref _connection, 0);
            if (connection != 0) { WinHttpCloseHandle(connection); }
            var session = Interlocked.Exchange(ref _session, 0);
            if (session != 0) { WinHttpCloseHandle(session); }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static unsafe void OnStatus(nint handle, nint context, uint status, nint information, uint length)
        {
            if (context == 0) { return; }
            var self = GCHandle.FromIntPtr(context);
            var request = (Request)self.Target!;
            switch (status)
            {
                case StatusSendRequestComplete or StatusHeadersAvailable:
                    request._pending?.TrySetResult(0);
                    break;
                case StatusDataAvailable:
                    request._pending?.TrySetResult(*(int*)information);
                    break;
                case StatusReadComplete:
                    request._pending?.TrySetResult((int)length);
                    break;
                case StatusRequestError:
                    // WINHTTP_ASYNC_RESULT は、ポインター幅の dwResult の後に dwError が並ぶ。
                    request._pending?.TrySetException(Failure(*(int*)(information + sizeof(nint)), "WinHTTP request"));
                    break;
                case StatusHandleClosing:
                    // このハンドルへの最後の通知。
                    self.Free();
                    break;
            }
        }

        private static nint Check(nint handle, string operation) =>
            handle != 0 ? handle : throw Failure(Marshal.GetLastPInvokeError(), operation);

        private static unsafe void SetOption(nint handle, uint option, uint value)
        {
            if (!WinHttpSetOption(handle, option, &value, sizeof(uint)))
            {
                throw Failure(Marshal.GetLastPInvokeError(), $"{nameof(WinHttpSetOption)}({option})");
            }
        }
    }

    /// <summary>応答の本文。届いた分だけを返し、読み取りごとの取り消しを要求全体の中断にする。</summary>
    private sealed class ResponseStream(Request request, long? length) : Stream
    {
        private long _received;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) { return 0; }
            // WinHttpReadData は指定の長さがたまるまで待つため、届いている量を先に調べる。
            var available = await request.RunAsync(static handle => WinHttpQueryDataAvailable(handle, 0),
                nameof(WinHttpQueryDataAvailable), cancellationToken).ConfigureAwait(false);
            var count = 0;
            if (available > 0)
            {
                var capacity = (uint)Math.Min(Math.Min(available, buffer.Length), request.Buffer.Length);
                var target = Marshal.UnsafeAddrOfPinnedArrayElement(request.Buffer, 0);
                count = await request.RunAsync(handle => WinHttpReadData(handle, target, capacity, 0),
                    nameof(WinHttpReadData), cancellationToken).ConfigureAwait(false);
            }
            if (count == 0 && length is { } expected && _received < expected)
            {
                throw new IOException("Connection closed before the response body was complete.");
            }
            request.Buffer.AsMemory(0, count).CopyTo(buffer);
            _received += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) { request.Dispose(); }
            base.Dispose(disposing);
        }
    }

    // winhttp.dll は KnownDLLs ではないので、アプリのフォルダーから読み込まないように検索先を限定する。
    [LibraryImport("winhttp.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint WinHttpOpen(string agent, uint accessType, string? proxy, string? bypass,
        uint flags);

    [LibraryImport("winhttp.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint WinHttpConnect(nint session, string server, ushort port, uint reserved);

    [LibraryImport("winhttp.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint WinHttpOpenRequest(nint connection, string verb, string path, string? version,
        string? referrer, nint acceptTypes, uint flags);

    [LibraryImport("winhttp.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpSendRequest(nint request, nint headers, uint headersLength, nint optional,
        uint optionalLength, uint totalLength, nint context);

    [LibraryImport("winhttp.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpReceiveResponse(nint request, nint reserved);

    [LibraryImport("winhttp.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool WinHttpQueryHeaders(nint request, uint infoLevel, nint name, char* buffer,
        uint* bufferLength, nint index);

    [LibraryImport("winhttp.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpQueryDataAvailable(nint request, nint available);

    [LibraryImport("winhttp.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpReadData(nint request, nint buffer, uint bytesToRead, nint bytesRead);

    [LibraryImport("winhttp.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool WinHttpSetOption(nint handle, uint option, void* buffer, uint bufferLength);

    [LibraryImport("winhttp.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial nint WinHttpSetStatusCallback(nint handle,
        delegate* unmanaged[Stdcall]<nint, nint, uint, nint, uint, void> callback, uint flags, nint reserved);

    [LibraryImport("winhttp.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpCloseHandle(nint handle);
}
