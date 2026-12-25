using Snapwell.Core.Geometry;
using Snapwell.Core.Overlay;

namespace Snapwell.App.Overlay;

/// <summary>
/// DirectComposition の描画を専用 STA で動かし、失敗したら既存のオーバーレイへ引き継ぐ接続。
/// 停止中はどちらの経路もスレッドを持たない。
/// </summary>
internal sealed class ZonePreviewSession : IZonePreviewPresenter
{
    private readonly object _gate = new();
    private readonly Func<long, IZonePreviewSurface> _createSurface;
    private readonly Func<IOverlayPresenter> _createFallback;
    private readonly Action<long, string, Exception?> _diagnostic;
    private ZonePreviewThread? _thread;
    private LayeredZonePreviewPresenter? _fallback;
    private (PixelRect WorkArea, Func<ZonePreviewScene> Create)? _current;
    private bool _enabled = true;
    private bool _disposed;

    internal ZonePreviewSession(Func<long, IZonePreviewSurface>? createSurface = null,
        Func<IOverlayPresenter>? createFallback = null, Action<long, string, Exception?>? diagnostic = null)
    {
        // ランチャーと同じログに書くので、どちらの経路の記録かを接頭辞で分ける。
        _diagnostic = (generation, state, exception) => diagnostic?.Invoke(generation, "dcomp-" + state, exception);
        _createSurface = createSurface ?? CreateWindow;
        _createFallback = createFallback ?? (() => new OverlaySession(interactive: false, diagnostic: diagnostic));
    }

    public void Request(PixelRect workArea, Func<ZonePreviewScene> create)
    {
        ZonePreviewThread? stopped = null;
        lock (_gate)
        {
            if (_disposed || !_enabled)
            {
                return;
            }

            _current = (workArea, create);
            if (_fallback is null)
            {
                try
                {
                    _thread ??= new(_createSurface, HandleFault, _diagnostic);
                    _thread.Request(create);
                }
                catch (Exception exception)
                {
                    stopped = FallBack(exception);
                }
            }
            else
            {
                _fallback.Request(workArea, create);
            }
        }

        // 停止の待機は、描画スレッドの失敗の通知と競合しないようロックの外で行う。
        stopped?.Dispose();
    }

    public void Hide()
    {
        ZonePreviewThread? stopped = null;
        lock (_gate)
        {
            _current = null;
            try
            {
                _thread?.Hide();
            }
            catch (Exception exception)
            {
                stopped = FallBack(exception);
            }

            _fallback?.Hide();
        }

        stopped?.Dispose();
    }

    /// <summary>止めるときは両方の経路を手放す。再開後の最初の表示では、DirectComposition からやり直す。</summary>
    internal void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _enabled = enabled;
        }

        if (!enabled)
        {
            Stop();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        Stop();
    }

    private void Stop()
    {
        ZonePreviewThread? thread;
        LayeredZonePreviewPresenter? fallback;
        lock (_gate)
        {
            (thread, _thread) = (_thread, null);
            (fallback, _fallback) = (_fallback, null);
            _current = null;
        }

        thread?.Dispose();
        fallback?.Dispose();
    }

    private void HandleFault(ZonePreviewThread thread)
    {
        lock (_gate)
        {
            // 停止や作り直しの後に届いた、古いスレッドの通知は捨てる。
            if (ReferenceEquals(_thread, thread))
            {
                FallBack(null);
            }
        }
    }

    /// <summary>
    /// ロックを持って呼ぶ。描画の失敗は要求より後に分かるので、表示中の内容を既存の経路で描き直す。
    /// 壊れた描画環境で表示のたびに失敗を待たないよう、次に止めるまで既存の経路を使い続ける。
    /// </summary>
    private ZonePreviewThread? FallBack(Exception? exception)
    {
        var stopped = _thread;
        _thread = null;
        _diagnostic(stopped?.Generation ?? 0, "fallback", exception);
        _fallback = new(_createFallback());
        if (_current is { } current)
        {
            _fallback.Request(current.WorkArea, current.Create);
        }

        return stopped;
    }

    private IZonePreviewSurface CreateWindow(long generation) => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        ? new DCompZonePreviewWindow(generation, _diagnostic)
        : throw new PlatformNotSupportedException();
}

/// <summary>最後の要求だけを専用 STA で処理し、失敗を一度だけ通知する。</summary>
internal sealed class ZonePreviewThread : IDisposable
{
    private static readonly Func<ZonePreviewScene?> _hide = () => null;
    private static long _nextGeneration;
    private readonly object _gate = new();
    private readonly Func<long, IZonePreviewSurface> _createSurface;
    private readonly Action<ZonePreviewThread> _onFaulted;
    private readonly Action<long, string, Exception?> _diagnostic;
    private readonly Thread _thread;
    private IZonePreviewSurface? _surface;
    private Func<ZonePreviewScene?>? _pending;
    private bool _disposed;
    private string _state = "window-create";

    internal ZonePreviewThread(Func<long, IZonePreviewSurface> createSurface, Action<ZonePreviewThread> onFaulted,
        Action<long, string, Exception?> diagnostic)
    {
        _createSurface = createSurface;
        _onFaulted = onFaulted;
        _diagnostic = diagnostic;
        Generation = Interlocked.Increment(ref _nextGeneration);
        _thread = new(Run) { IsBackground = true, Name = "Snapwell zone preview" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    internal long Generation { get; }

    internal void Request(Func<ZonePreviewScene> create) => Enqueue(create);

    internal void Hide() => Enqueue(_hide);

    /// <summary>描画が止まっていても、終了を待ち続けない。</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                _pending = null;
                try
                {
                    _surface?.Wake();
                }
                catch (Exception exception)
                {
                    _diagnostic(Generation, "stop-wake-failed", exception);
                }
            }
        }

        if (Thread.CurrentThread != _thread && !_thread.Join(TimeSpan.FromMilliseconds(250)))
        {
            _diagnostic(Generation, "stop-timeout", null);
        }
    }

    private void Enqueue(Func<ZonePreviewScene?> create)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // 未処理の要求があれば起床通知は送信済みなので、内容だけを置き換える。
            var wake = _pending is null;
            _pending = create;
            if (wake)
            {
                _surface?.Wake();
            }
        }
    }

    private void Run()
    {
        IZonePreviewSurface? surface = null;
        Exception? failure = null;
        try
        {
            surface = _createSurface(Generation);
            lock (_gate)
            {
                _surface = surface;
            }

            _state = "message-loop";
            surface.Run(() => Process(surface));
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        bool faulted;
        lock (_gate)
        {
            // 停止の要求なしにループが戻った場合も、次の要求を受け取れないので失敗とみなす。
            faulted = !_disposed;
            _disposed = true;
            _pending = null;
            _surface = null;
        }

        if (faulted || failure is not null)
        {
            _diagnostic(Generation, _state, failure);
        }

        try
        {
            surface?.Dispose();
        }
        catch (Exception exception)
        {
            _diagnostic(Generation, "cleanup-failed", exception);
        }

        // 壊れた表示を片付けてから、ロックを持たずに通知する。
        if (faulted)
        {
            _onFaulted(this);
        }
    }

    private bool Process(IZonePreviewSurface surface)
    {
        Func<ZonePreviewScene?>? pending;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            pending = _pending;
            _pending = null;
        }

        if (pending is null)
        {
            return true;
        }

        _state = "scene";
        var scene = pending();
        // 計算中に閉じるか置き換えられた要求を表示しない。新しい要求と停止の起床通知は届いている。
        if (!IsCurrent())
        {
            return true;
        }

        if (scene is { IsEmpty: false })
        {
            _state = "show";
            surface.Show(scene, IsCurrent);
        }
        else
        {
            _state = "hide";
            surface.Hide();
        }

        _state = "message-loop";
        return true;
    }

    /// <summary>処理中の要求が、新しい要求・消去・停止のどれにも追い越されていないか。</summary>
    private bool IsCurrent()
    {
        lock (_gate)
        {
            return !_disposed && _pending is null;
        }
    }
}
