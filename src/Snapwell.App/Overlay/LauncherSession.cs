namespace Snapwell.App.Overlay;

/// <summary>
/// ランチャーを DirectComposition で描き、失敗したら既存のオーバーレイへ引き継ぐ接続。
/// 引き継ぐ間もランチャーは開いたままにする。停止中はどちらの経路もスレッドを持たない。
/// </summary>
internal sealed class LauncherSession : ILauncherPresenter
{
    private readonly object _gate = new();
    private readonly Func<long, ILauncherSurface> _createSurface;
    private readonly Func<IOverlayPresenter> _createFallback;
    private readonly Action<long, string, Exception?> _diagnostic;
    private LauncherThread? _thread;
    private LayeredLauncherPresenter? _fallback;
    private LauncherRequest? _current;
    private bool _fallbackFaulted;
    private bool _enabled = true;
    private bool _disposed;

    internal LauncherSession(Func<long, ILauncherSurface>? createSurface = null,
        Func<IOverlayPresenter>? createFallback = null, Action<long, string, Exception?>? diagnostic = null)
    {
        // 区画プレビューや既存の経路と同じログに書くので、接頭辞で分ける。
        _diagnostic = (generation, state, exception) =>
            diagnostic?.Invoke(generation, "launcher-dcomp-" + state, exception);
        _createSurface = createSurface ?? CreateWindow;
        _createFallback = createFallback ?? (() => new OverlaySession(interactive: true, diagnostic: diagnostic));
    }

    public event Action<OverlayPointer>? Pointer;
    public event Action? Faulted;
    public event Action? DragInterrupted;

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                // 失敗したスレッドは、通知が届いて引き継ぎが済むまで残る。その間に閉じさせない。
                return !_disposed && _enabled && (_fallback?.IsAvailable ?? _thread is not null);
            }
        }
    }

    public void Request(LauncherRequest request)
    {
        LauncherThread? stopped = null;
        var fellBack = false;
        lock (_gate)
        {
            if (_disposed || !_enabled)
            {
                return;
            }

            _current = request;
            if (_fallback is null)
            {
                try
                {
                    _thread ??= new(_createSurface, ForwardPointer, HandleFault, _diagnostic);
                    _thread.Request(request);
                }
                catch (Exception exception)
                {
                    stopped = FallBack(exception);
                    fellBack = true;
                }
            }
            else
            {
                _fallback.Request(request);
            }
        }

        // 停止の待機は、描画スレッドの失敗の通知と競合しないようロックの外で行う。
        if (fellBack)
        {
            DragInterrupted?.Invoke();
            stopped?.Dispose();
        }

        RaisePendingFault();
    }

    public void Hide()
    {
        LauncherThread? stopped = null;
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
        RaisePendingFault();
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
        LauncherThread? thread;
        LayeredLauncherPresenter? fallback;
        lock (_gate)
        {
            (thread, _thread) = (_thread, null);
            (fallback, _fallback) = (_fallback, null);
            _current = null;
            _fallbackFaulted = false;
        }

        thread?.Dispose();
        if (fallback is not null)
        {
            fallback.Pointer -= ForwardFallbackPointer;
            fallback.Faulted -= HandleFallbackFault;
            fallback.Dispose();
        }
    }

    private void HandleFault(LauncherThread thread)
    {
        lock (_gate)
        {
            // 停止や作り直しの後に届いた、古いスレッドの通知は捨てる。
            if (!ReferenceEquals(_thread, thread))
            {
                return;
            }
        }

        // 失敗したスレッドはもう入力を渡さない。引き継ぎ先の入力が届き始める前に、進行中のドラッグを終わらせる。
        DragInterrupted?.Invoke();
        lock (_gate)
        {
            if (ReferenceEquals(_thread, thread))
            {
                FallBack(null);
            }
        }

        RaisePendingFault();
    }

    /// <summary>
    /// ロックを持って呼ぶ。描画の失敗は要求より後に分かるので、表示中の内容を既存の経路で描き直す。
    /// 壊れた描画環境で表示のたびに失敗を待たないよう、次に止めるまで既存の経路を使い続ける。
    /// </summary>
    private LauncherThread? FallBack(Exception? exception)
    {
        var stopped = _thread;
        _thread = null;
        _diagnostic(stopped?.Generation ?? 0, "fallback", exception);
        _fallback = new(_createFallback());
        _fallback.Pointer += ForwardFallbackPointer;
        _fallback.Faulted += HandleFallbackFault;
        if (_current is { } current)
        {
            _fallback.Request(current);
        }

        return stopped;
    }

    // ランチャーは自分のロックを持って要求してくるので、このロックを持ったまま外へ通知しない。
    private void ForwardPointer(LauncherThread thread, OverlayPointer pointer)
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
        // 既存の経路は要求や消去の呼び出しの中でも失敗を通知する。そのときはロックを放してから伝える。
        if (Monitor.IsEntered(_gate))
        {
            _fallbackFaulted = true;
        }
        else
        {
            Faulted?.Invoke();
        }
    }

    private void RaisePendingFault()
    {
        lock (_gate)
        {
            if (!_fallbackFaulted)
            {
                return;
            }

            _fallbackFaulted = false;
        }

        Faulted?.Invoke();
    }

    private ILauncherSurface CreateWindow(long generation) => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        ? new DCompLauncherWindow(generation, _diagnostic)
        : throw new PlatformNotSupportedException();
}

/// <summary>最後の要求だけを専用 STA で処理し、入力を配送して、失敗を一度だけ通知する。</summary>
internal sealed class LauncherThread : IDisposable
{
    private static long _nextGeneration;
    private readonly object _gate = new();
    private readonly Func<long, ILauncherSurface> _createSurface;
    private readonly Action<LauncherThread, OverlayPointer> _onPointer;
    private readonly Action<LauncherThread> _onFaulted;
    private readonly Action<long, string, Exception?> _diagnostic;
    private readonly Thread _thread;
    private ILauncherSurface? _surface;
    private LauncherRequest? _pending;
    private OverlayPointer? _pendingMove;
    private bool _hidePending;
    private bool _disposed;
    private string _state = "window-create";

    internal LauncherThread(Func<long, ILauncherSurface> createSurface, Action<LauncherThread, OverlayPointer> onPointer,
        Action<LauncherThread> onFaulted, Action<long, string, Exception?> diagnostic)
    {
        _createSurface = createSurface;
        _onPointer = onPointer;
        _onFaulted = onFaulted;
        _diagnostic = diagnostic;
        Generation = Interlocked.Increment(ref _nextGeneration);
        _thread = new(Run) { IsBackground = true, Name = "Snapwell launcher" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    internal long Generation { get; }

    internal void Request(LauncherRequest request) => Enqueue(request);

    internal void Hide() => Enqueue(null);

    /// <summary>描画が止まっていても、終了を待ち続けない。</summary>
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

    private void Enqueue(LauncherRequest? request)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // 未処理の仕事があれば起床通知は送信済みなので、内容だけを置き換える。
            var wake = !HasWork;
            _pending = request;
            if (request is null)
            {
                _pendingMove = null;
                // 直後の要求が上書きしても、非表示時の解放は省略しない。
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
                // 要求は呼び出し側が別の経路へ引き継ぐ。後で目を覚ましても、同じ要求を二重に描かない。
                _disposed = true;
                _pending = null;
                throw;
            }
        }
    }

    private void Run()
    {
        ILauncherSurface? surface = null;
        Exception? failure = null;
        try
        {
            surface = _createSurface(Generation);
            lock (_gate)
            {
                _surface = surface;
            }

            surface.Pointer += OnPointer;
            _state = "message-loop";
            surface.Run(() => Process(surface));
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        LauncherPanelRenderer.ReleaseCurrent();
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
            _diagnostic(Generation, _state, failure);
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

        // 壊れた表示を片付けてから、ロックを持たずに通知する。
        if (faulted)
        {
            _onFaulted(this);
        }
    }

    private bool Process(ILauncherSurface surface)
    {
        OverlayPointer? move;
        lock (_gate)
        {
            (move, _pendingMove) = (_pendingMove, null);
        }

        // 移動で選択が変われば新しい要求が届くので、先に配送して古い内容を描かない。
        if (move is not null)
        {
            _onPointer(this, move);
        }

        LauncherRequest? pending;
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
            _state = "hide";
            LauncherPanelRenderer.ReleaseCurrent();
            surface.Hide();
        }

        if (pending is not null)
        {
            _state = "scene";
            var frame = pending.Create();
            // 計算中に閉じるか置き換えられた要求を表示しない。新しい要求と停止の起床通知は届いている。
            if (IsCurrent())
            {
                _state = "show";
                if (surface.Show(frame, IsCurrent))
                {
                    pending.Presented();
                }
            }
        }

        _state = "message-loop";
        return true;
    }

    /// <summary>
    /// 処理中の要求が、新しい要求・消去・停止のどれにも追い越されていないか。
    /// 届いただけの移動は内容を変えないので数えない。
    /// </summary>
    private bool IsCurrent()
    {
        lock (_gate)
        {
            return !_disposed && _pending is null && !_hidePending;
        }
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

            // 押下・解放の前の移動を配送し、ドラッグの端点の順序を保つ。
            (move, _pendingMove) = (_pendingMove, null);
        }

        if (move is not null)
        {
            _onPointer(this, move);
        }

        _onPointer(this, pointer);
    }
}
