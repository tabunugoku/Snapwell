using Snapwell.App.Motion;
using Snapwell.Core.Wheel;

namespace Snapwell.App.Overlay;

/// <summary>
/// ホイールを DirectComposition で描き、失敗したら既存のオーバーレイへ引き継ぐ接続。引き継ぐ間も開いたままにする。
/// </summary>
internal sealed class WheelSession : IWheelPresenter
{
    private readonly object _gate = new();
    private readonly Func<long, IWheelSurface> _createSurface;
    private readonly Func<IOverlayPresenter> _createFallback;
    private readonly Action<long, string, Exception?> _diagnostic;
    private WheelThread? _thread;
    private IOverlayPresenter? _fallback;
    private WheelScene? _current;
    private bool _fallbackFailed;
    private bool _enabled = true;
    private bool _disposed;
    // 表示内容が変わるたびに増やす。ロックの外で出した代替の描画が、古くなっていないかを調べる。
    private long _version;

    internal WheelSession(IMotionPreference preference, Func<long, IWheelSurface>? createSurface = null,
        Func<IOverlayPresenter>? createFallback = null, Action<long, string, Exception?>? diagnostic = null)
    {
        _diagnostic = (generation, state, exception) =>
            diagnostic?.Invoke(generation, "wheel-dcomp-" + state, exception);
        _createSurface = createSurface ?? (generation => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            ? new DCompWheelWindow(generation, preference, _diagnostic)
            : throw new PlatformNotSupportedException());
        _createFallback = createFallback ?? (() => new OverlaySession(interactive: true, diagnostic: diagnostic));
    }

    public event Action<OverlayPointer>? Pointer;
    public event Action? Faulted;

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                // 引き継ぎ先は最初の要求までスレッドを持たないので、失敗の通知があるまでは使えるとみなす。
                return !_disposed && _enabled && (_fallback is not null ? !_fallbackFailed : _thread is not null);
            }
        }
    }

    public void Show(WheelScene scene)
    {
        WheelThread? stopped = null;
        IOverlayPresenter? fallback;
        lock (_gate)
        {
            if (_disposed || !_enabled)
            {
                return;
            }

            _current = scene;
            _version++;
            _fallbackFailed = false;
            if (_fallback is null)
            {
                try
                {
                    _thread ??= new(_createSurface, ForwardPointer, HandleFault, _diagnostic);
                    _thread.Show(scene);
                    return;
                }
                catch (Exception exception)
                {
                    stopped = FallBack(exception);
                }
            }

            fallback = _fallback;
        }

        // 停止の待機と要求は、通知と競合しないようロックの外で行う。
        stopped?.Dispose();
        Sync(fallback!);
    }

    public void Hide()
    {
        WheelThread? stopped = null;
        IOverlayPresenter? fallback;
        lock (_gate)
        {
            _current = null;
            _version++;
            try
            {
                _thread?.Hide();
            }
            catch (Exception exception)
            {
                stopped = FallBack(exception);
            }

            fallback = _fallback;
        }

        stopped?.Dispose();
        if (fallback is not null)
        {
            Sync(fallback);
        }
    }

    /// <summary>止めるときは両方の経路を手放す。再開後は DirectComposition からやり直す。</summary>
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
        WheelThread? thread;
        IOverlayPresenter? fallback;
        lock (_gate)
        {
            (thread, _thread) = (_thread, null);
            (fallback, _fallback) = (_fallback, null);
            _current = null;
            _version++;
        }

        thread?.Dispose();
        if (fallback is not null)
        {
            fallback.Pointer -= ForwardFallbackPointer;
            fallback.Faulted -= HandleFallbackFault;
            fallback.Dispose();
        }
    }

    // 最新の状態を代替の経路へ反映する。要求は同期の通知で本体へ戻るのでロックの外で出し、
    // その間に状態が変わっていたら反映し直す。閉じた後の古い要求で、ウィンドウを出し直さないため。
    private void Sync(IOverlayPresenter fallback)
    {
        long version;
        WheelScene? scene;
        lock (_gate)
        {
            (version, scene) = (_version, _current);
        }

        while (true)
        {
            if (scene is null)
            {
                fallback.Hide();
            }
            else
            {
                var latest = scene;
                fallback.Request(WheelArt.Bounds(latest), () => WheelArt.Rasterize(latest));
            }

            lock (_gate)
            {
                if (version == _version)
                {
                    return;
                }

                (version, scene) = (_version, _current);
            }
        }
    }

    // ロックを持って呼ぶ。壊れた描画環境で失敗を繰り返さないよう、次に止めるまで代替の経路を使う。
    private WheelThread? FallBack(Exception? exception)
    {
        var stopped = _thread;
        _thread = null;
        _diagnostic(stopped?.Generation ?? 0, "fallback", exception);
        _fallback = _createFallback();
        _fallback.Pointer += ForwardFallbackPointer;
        _fallback.Faulted += HandleFallbackFault;
        return stopped;
    }

    private void HandleFault(WheelThread thread)
    {
        IOverlayPresenter fallback;
        lock (_gate)
        {
            // 停止や作り直しの後に届いた、古いスレッドの通知は捨てる。
            if (!ReferenceEquals(_thread, thread))
            {
                return;
            }

            FallBack(null);
            fallback = _fallback!;
        }

        Sync(fallback);
    }

    private void ForwardPointer(WheelThread thread, OverlayPointer pointer)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_thread, thread))
            {
                return;
            }
        }

        Pointer?.Invoke(pointer);
    }

    private void ForwardFallbackPointer(OverlayPointer pointer) => Pointer?.Invoke(pointer);

    private void HandleFallbackFault()
    {
        // 要求の中から呼ばれることがあるので、ロックを持たずに書いて通知する。
        Volatile.Write(ref _fallbackFailed, true);
        Faulted?.Invoke();
    }
}

/// <summary>最後の要求だけを専用 STA で処理し、入力を配送して、失敗を一度だけ通知する。</summary>
internal sealed class WheelThread : IDisposable
{
    private static long _nextGeneration;
    private readonly object _gate = new();
    private readonly Func<long, IWheelSurface> _createSurface;
    private readonly Action<WheelThread, OverlayPointer> _onPointer;
    private readonly Action<WheelThread> _onFaulted;
    private readonly Action<long, string, Exception?> _diagnostic;
    private readonly Thread _thread;
    private IWheelSurface? _surface;
    private WheelScene? _pending;
    private OverlayPointer? _pendingMove;
    private bool _hidePending;
    private bool _disposed;

    internal WheelThread(Func<long, IWheelSurface> createSurface, Action<WheelThread, OverlayPointer> onPointer,
        Action<WheelThread> onFaulted, Action<long, string, Exception?> diagnostic)
    {
        _createSurface = createSurface;
        _onPointer = onPointer;
        _onFaulted = onFaulted;
        _diagnostic = diagnostic;
        Generation = Interlocked.Increment(ref _nextGeneration);
        _thread = new(Run) { IsBackground = true, Name = "Snapwell wheel" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    internal long Generation { get; }

    internal void Show(WheelScene scene) => Enqueue(scene);

    internal void Hide() => Enqueue(null);

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                _pending = null;
                _pendingMove = null;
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

    private bool HasWork => _pending is not null || _pendingMove is not null || _hidePending;

    private void Enqueue(WheelScene? scene)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var wake = !HasWork;
            _pending = scene;
            if (scene is null)
            {
                _pendingMove = null;
                _hidePending = true;
            }

            if (!wake)
            {
                return;
            }

            try
            {
                _surface?.Wake();
            }
            catch (Exception)
            {
                // 要求は呼び出し側が別の経路へ引き継ぐ。
                _disposed = true;
                _pending = null;
                throw;
            }
        }
    }

    private void Run()
    {
        IWheelSurface? surface = null;
        Exception? failure = null;
        try
        {
            surface = _createSurface(Generation);
            lock (_gate)
            {
                _surface = surface;
            }

            surface.Pointer += OnPointer;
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
            _pendingMove = null;
            _surface = null;
        }

        if (faulted || failure is not null)
        {
            _diagnostic(Generation, "loop-failed", failure);
        }

        try
        {
            if (surface is not null)
            {
                surface.Pointer -= OnPointer;
                surface.Dispose();
            }
        }
        catch (Exception exception)
        {
            _diagnostic(Generation, "cleanup-failed", exception);
        }

        if (faulted)
        {
            _onFaulted(this);
        }
    }

    private bool Process(IWheelSurface surface)
    {
        OverlayPointer? move;
        lock (_gate)
        {
            (move, _pendingMove) = (_pendingMove, null);
        }

        // 移動でホバーが変われば新しい要求が届くので、先に配送して古い内容を描かない。
        if (move is not null)
        {
            _onPointer(this, move);
        }

        WheelScene? pending;
        bool hide;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            (pending, _pending) = (_pending, null);
            (hide, _hidePending) = (_hidePending, false);
        }

        if (hide)
        {
            surface.Hide();
        }

        if (pending is not null)
        {
            surface.Show(pending);
        }

        return true;
    }

    private void OnPointer(OverlayPointer pointer)
    {
        OverlayPointer? move;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (pointer.Kind == OverlayPointerKind.Move)
            {
                var wake = !HasWork;
                _pendingMove = pointer;
                if (wake)
                {
                    _surface?.Wake();
                }

                return;
            }

            // 押下・解放の前の移動を配送し、順序を保つ。
            (move, _pendingMove) = (_pendingMove, null);
        }

        if (move is not null)
        {
            _onPointer(this, move);
        }

        _onPointer(this, pointer);
    }
}
