using Snapwell.App.Dragging;
using Snapwell.App.Motion;
using Snapwell.Core.Commands;
using Snapwell.Core.Geometry;
using Snapwell.Core.Layout;
using Snapwell.Core.Rules;
using Snapwell.Core.Settings;
using Snapwell.Core.Snapping;
using Snapwell.Core.Wheel;
using Snapwell.Platform.Hooks;
using Snapwell.Platform.Monitors;
using Snapwell.Platform.Windows;
using Windows.Win32;

namespace Snapwell.App.Hotkeys;

/// <summary>キー操作から前面ウィンドウの配置を計画する。</summary>
internal sealed class HotkeyCommandExecutor(IWindowInspector inspector, IMonitorSource monitors,
    IMotionEngine motion, IWindowPositionApi positionApi, Func<PortableSettings> settings,
    Func<bool> enabled, Action toggleEnabled, uint ownProcessId, Action? openLauncher = null,
    Func<Vec2?>? cursorPosition = null, Func<nint, IReadOnlyList<PixelRect>>? neighbors = null,
    WindowTargetResolver? targets = null, Action? openWheel = null, WindowRestoreHistory? history = null,
    Action<nint>? openLauncherFor = null)
{
    private readonly object _gate = new();
    private readonly WindowTargetResolver _targets = targets ?? new(new Win32ProcessNameSource(), settings, ownProcessId);
    private readonly HashSet<nint> _restoring = [];
    private bool _stopped;

    internal void Stop()
    {
        lock (_gate)
        {
            _stopped = true;
        }
    }

    internal void Handle(KeyChord chord) => Dispatch((WindowCommand)chord.Id, null);

    /// <summary>前面ではなく指定したウィンドウを対象に、キー操作と同じ経路で実行する。</summary>
    internal void ExecuteForTarget(WindowCommand command, nint handle) => Dispatch(command, handle);

    // selected が null なら、実行の時点の前面ウィンドウを対象にする。
    private void Dispatch(WindowCommand command, nint? selected)
    {
        if (Volatile.Read(ref _stopped) || !Enum.IsDefined(command))
        {
            return;
        }

        if (command == WindowCommand.ToggleEnabled)
        {
            toggleEnabled();
            return;
        }

        if (!enabled())
        {
            return;
        }

        if (command == WindowCommand.OpenLauncher)
        {
            if (selected is { } handle)
            {
                openLauncherFor?.Invoke(handle);
            }
            else
            {
                openLauncher?.Invoke();
            }

            return;
        }

        if (command == WindowCommand.OpenWheel)
        {
            openWheel?.Invoke();
            return;
        }

        if (TryGetArrangeLayout(command, out var layout))
        {
            Arrange(layout, selected);
            return;
        }

        if (command == WindowCommand.ArrangeAllMonitors)
        {
            var areas = monitors.GetMonitors().Select(monitor => monitor.ToMonitorArea()).ToArray();
            var windows = GetArrangementWindows();
            foreach (var monitor in areas)
            {
                Arrange(ArrangeLayout.Grid, areas, monitor, windows);
            }

            return;
        }

        Execute(command, selected ?? inspector.GetForegroundWindow());
    }

    internal void Place(nint handle, PixelRect target, PixelRect workArea) =>
        Execute(default, handle, target, workArea);

    /// <summary>ホイールの最小化・常に手前・閉じる操作を、専用のスレッドで送る。</summary>
    internal void RunWindowAction(nint handle, WheelAction action)
    {
        if (Volatile.Read(ref _stopped) || !enabled() || handle == 0 || !inspector.TryInspect(handle, out var window) ||
            !_targets.Resolve(window).IsTarget)
        {
            return;
        }

        Func<nint, bool>? run = action switch
        {
            WheelAction.Minimize => positionApi.Minimize,
            WheelAction.ToggleTopMost => positionApi.ToggleTopMost,
            WheelAction.CloseWindow => positionApi.CloseWindow,
            _ => null,
        };
        if (run is null)
        {
            return;
        }

        // 応答しないアプリへの呼び出しが戻らなくても、入力の配送を止めない。
        new Thread(() =>
        {
            try
            {
                run(handle);
            }
            catch (Exception)
            {
                // 閉じたウィンドウなどの失敗を背景スレッドの外へ出さない。
            }
        })
        {
            IsBackground = true,
            Name = $"Snapwell window action {handle}",
        }.Start();
    }

    /// <summary>隣接吸着の配置先を、実行と同じ計画で返す。予告できない場合は null。</summary>
    internal PixelRect? PreviewAdjacent(nint handle, WindowCommand command)
    {
        // 最大化中は解除してから計画するので、今の寸法からは予告できない。
        if (Direction(command) is not { } direction || !inspector.TryInspect(handle, out var window) ||
            window.IsMaximized)
        {
            return null;
        }

        var areas = monitors.GetMonitors().Select(monitor => monitor.ToMonitorArea()).ToArray();
        return areas.Length == 0 ? null : PlanAdjacent(direction, window, settings(), areas).Target;
    }

    /// <summary>スナップ前の矩形へ戻す。戻す移動は復元の履歴に残さない。</summary>
    internal void PlaceRestored(nint handle, PixelRect target, PixelRect workArea)
    {
        // 作業領域の外にはみ出していた元の位置を、壁が押し戻さないようにする。
        var left = Math.Min(workArea.X, target.X);
        var top = Math.Min(workArea.Y, target.Y);
        var walls = new PixelRect(left, top, Math.Max(workArea.Right, target.Right) - left,
            Math.Max(workArea.Bottom, target.Bottom) - top);
        Execute(default, handle, target, walls, record: false);
    }

    /// <summary>ドラッグの開始時に、動かす前の矩形を残す。吸着の移動中は最初の記録を保つ。</summary>
    internal void RememberBeforeDrag(nint handle)
    {
        if (history is not null && !motion.IsMoving(handle) && inspector.TryInspect(handle, out var window) &&
            !window.IsMaximized && _targets.Resolve(window).IsTarget)
        {
            history.RecordBeforeMove(handle, window.VisualBounds, false);
        }
    }

    /// <summary>閉じたウィンドウの復元の記録を捨てる。</summary>
    internal void Forget(nint handle) => history?.Remove(handle);

    /// <summary>前面ウィンドウに依存せず、カーソルがあるモニターをグリッドで整列する。</summary>
    internal void ArrangeCurrentMonitor()
    {
        if (Volatile.Read(ref _stopped) || !enabled())
        {
            return;
        }

        var point = cursorPosition is null ? GetCursorPosition() : cursorPosition();
        var monitorInfos = monitors.GetMonitors();
        var areas = monitorInfos.Select(monitor => monitor.ToMonitorArea()).ToArray();
        if (point is not { } cursor || areas.Length == 0)
        {
            return;
        }

        // タスクバー上でも、作業領域への距離よりカーソルを含むモニター全体の領域を優先する。
        var targetMonitor = monitorInfos.FirstOrDefault(monitor => monitor.Bounds.Contains(cursor))?.ToMonitorArea()
            ?? CommandPlanner.SelectMonitor(new((int)cursor.X, (int)cursor.Y, 0, 0), areas);
        Arrange(ArrangeLayout.Grid, areas, targetMonitor, GetArrangementWindows());
    }

    private static Vec2? GetCursorPosition() =>
        PInvoke.GetCursorPos(out var point) ? new(point.X, point.Y) : null;

    private static bool TryGetArrangeLayout(WindowCommand command, out ArrangeLayout layout)
    {
        switch (command)
        {
            case WindowCommand.ArrangeGrid:
                layout = ArrangeLayout.Grid;
                return true;
            case WindowCommand.ArrangeColumns:
                layout = ArrangeLayout.Columns;
                return true;
            case WindowCommand.ArrangeRows:
                layout = ArrangeLayout.Rows;
                return true;
            case WindowCommand.ArrangeMainAndStack:
                layout = ArrangeLayout.MainAndStack;
                return true;
            default:
                layout = default;
                return false;
        }
    }

    private void Arrange(ArrangeLayout layout, nint? selected)
    {
        if (Volatile.Read(ref _stopped) || !enabled())
        {
            return;
        }

        var foregroundHandle = selected ?? inspector.GetForegroundWindow();
        if (foregroundHandle == 0 || !inspector.TryInspect(foregroundHandle, out var foreground) ||
            !_targets.Resolve(foreground).IsTarget)
        {
            return;
        }

        var areas = monitors.GetMonitors().Select(monitor => monitor.ToMonitorArea()).ToArray();
        if (areas.Length == 0)
        {
            return;
        }

        var targetMonitor = CommandPlanner.SelectMonitor(foreground.VisualBounds, areas);
        Arrange(layout, areas, targetMonitor, GetArrangementWindows(), foregroundHandle);
    }

    private IReadOnlyList<WindowSnapshot> GetArrangementWindows()
    {
        var windows = new List<WindowSnapshot>();
        var seen = new HashSet<nint>();
        foreach (var handle in inspector.GetTopLevelWindows())
        {
            if (handle == 0 || !seen.Add(handle) || !inspector.TryInspect(handle, out var window))
            {
                continue;
            }

            // ポップアップと所有されたダイアログの既定の除外は、明示した配置ルールで上書きできる。
            var target = _targets.Resolve(window);
            if (target.Kind is not (WindowKind.Normal or WindowKind.FixedSize) || !target.IsTarget ||
                inspector.GetOwner(handle) != 0 && target.Placement == PlacementRule.Inherit)
            {
                continue;
            }

            windows.Add(window);
        }

        return windows;
    }

    private void Arrange(ArrangeLayout layout, IReadOnlyList<MonitorArea> areas, MonitorArea targetMonitor,
        IReadOnlyList<WindowSnapshot> candidates, nint? mainHandle = null)
    {
        var windows = candidates.Where(window =>
            CommandPlanner.SelectMonitor(window.VisualBounds, areas) == targetMonitor).ToArray();
        if (windows.Length == 0)
        {
            return;
        }

        var current = windows.Select(window => window.VisualBounds).ToArray();
        var mainIndex = mainHandle is { } handle ? Array.FindIndex(windows, window => window.Handle == handle) : -1;
        var order = WindowArrangement.Order(layout, current, mainIndex);
        var physicalSpacing = MonitorGridResolver.Spacing(settings(), targetMonitor.Id).ToPhysical(targetMonitor.Scale);
        var targets = WindowArrangement.Arrange(layout, targetMonitor.WorkArea, physicalSpacing, windows.Length);
        if (targets is null)
        {
            return;
        }

        for (var i = 0; i < order.Count; i++)
        {
            Place(windows[order[i]].Handle, targets[i], targetMonitor.WorkArea);
        }
    }

    private void Execute(WindowCommand command, nint handle, PixelRect? selected = null, PixelRect? area = null,
        bool record = true)
    {
        lock (_gate)
        {
            if (_stopped || _restoring.Contains(handle))
            {
                return;
            }
        }

        if (!enabled() || handle == 0 || !inspector.TryInspect(handle, out var window) ||
            _targets.Resolve(window) is not { IsTarget: true } target)
        {
            return;
        }

        if (!window.IsMaximized)
        {
            PlanAndRequest(command, window, target, selected, area, record);
            return;
        }

        lock (_gate)
        {
            if (_stopped || !_restoring.Add(handle))
            {
                return;
            }
        }

        // ShowWindow が戻らなくても配送とほかのウィンドウを止めない。実機未確認。
        var maximized = window.VisualBounds;
        var thread = new Thread(() => RestoreAndRequest(command, handle, selected, area, record, maximized))
        {
            IsBackground = true,
            Name = $"Snapwell restore {handle}",
        };
        try
        {
            thread.Start();
        }
        catch
        {
            lock (_gate)
            {
                _restoring.Remove(handle);
            }

            throw;
        }
    }

    private void RestoreAndRequest(WindowCommand command, nint handle, PixelRect? selected, PixelRect? area,
        bool record, PixelRect maximized)
    {
        try
        {
            // 最大化中の寸法や不可視枠は使わず、通常状態を取り直して計画する。実機未確認。
            if (!Volatile.Read(ref _stopped) && positionApi.Restore(handle) &&
                inspector.TryInspect(handle, out var window) && !window.IsMaximized &&
                _targets.Resolve(window) is { IsTarget: true } target)
            {
                PlanAndRequest(command, window, target, selected, area, record, maximized);
            }
        }
        catch (Exception)
        {
            // 閉じたウィンドウなどの失敗を背景スレッドの外へ出さない。
        }
        finally
        {
            lock (_gate)
            {
                _restoring.Remove(handle);
            }
        }
    }

    private static AdjacentDirection? Direction(WindowCommand command) => command switch
    {
        WindowCommand.SnapAdjacentLeft => AdjacentDirection.Left,
        WindowCommand.SnapAdjacentRight => AdjacentDirection.Right,
        WindowCommand.SnapAdjacentUp => AdjacentDirection.Up,
        WindowCommand.SnapAdjacentDown => AdjacentDirection.Down,
        _ => null,
    };

    private (PixelRect? Target, PixelRect WorkArea) PlanAdjacent(AdjacentDirection direction, WindowSnapshot window,
        PortableSettings options, MonitorArea[] areas)
    {
        var monitor = CommandPlanner.SelectMonitor(window.VisualBounds, areas);
        return (AdjacentSnapPlanner.Plan(direction, window.VisualBounds, neighbors?.Invoke(window.Handle) ?? [],
            monitor, MonitorGridResolver.Spacing(options, monitor.Id).ToPhysical(monitor.Scale)), monitor.WorkArea);
    }

    private void PlanAndRequest(WindowCommand command, WindowSnapshot window, WindowTarget resolved,
        PixelRect? selected, PixelRect? area, bool record, PixelRect? maximized = null)
    {
        var options = settings();
        // 目標と作業領域が渡された整列では、モニターを列挙しない。
        MonitorArea[]? cachedAreas = null;
        MonitorArea[] Areas() => cachedAreas ??=
            monitors.GetMonitors().Select(monitor => monitor.ToMonitorArea()).ToArray();
        var direction = Direction(command);
        PixelRect? target;
        if (selected is null && direction is { } adjacent)
        {
            var areas = Areas();
            if (areas.Length == 0)
            {
                return;
            }

            (target, var work) = PlanAdjacent(adjacent, window, options, areas);
            area ??= work;
        }
        else
        {
            target = selected ?? MonitorGridResolver.PlanCommand(options, command, window.VisualBounds,
                resolved.CanResize, Areas());
        }

        if (target is not { } bounds)
        {
            return;
        }

        var walls = area ?? CommandPlanner.SelectMonitor(bounds, Areas()).WorkArea;
        if (selected is null && direction is not null)
        {
            // モーション削減時の包含補正でも、直交軸と大きすぎる寸法を保つ。
            var current = window.VisualBounds;
            var left = Math.Min(walls.X, Math.Min(current.X, bounds.X));
            var top = Math.Min(walls.Y, Math.Min(current.Y, bounds.Y));
            var right = Math.Max(walls.Right, Math.Max(current.Right, bounds.Right));
            var bottom = Math.Max(walls.Bottom, Math.Max(current.Bottom, bounds.Bottom));
            walls = new(left, top, right - left, bottom - top);
        }

        if (selected is not null && !resolved.CanResize)
        {
            var current = window.VisualBounds;
            var fits = current.Width <= bounds.Width && current.Height <= bounds.Height;
            var x = bounds.X + (fits ? (bounds.Width - current.Width) / 2 : 0);
            var y = bounds.Y + (fits ? (bounds.Height - current.Height) / 2 : 0);
            bounds = new(Math.Clamp(x, walls.X, Math.Max(walls.X, walls.Right - current.Width)),
                Math.Clamp(y, walls.Y, Math.Max(walls.Y, walls.Bottom - current.Height)),
                current.Width, current.Height);
        }
        // enabled と Request は待機集合のロックの外で呼ぶ。
        // この確認と Request の間に終了した場合も、MotionEngine が破棄後の要求を捨てる。
        if (!enabled() || Volatile.Read(ref _stopped))
        {
            return;
        }

        if (record && history is not null)
        {
            // 移動中の途中の矩形は、スナップ前の状態ではないので残さない。
            if (!motion.IsMoving(window.Handle))
            {
                history.RecordBeforeMove(window.Handle, maximized ?? window.VisualBounds, maximized is not null);
            }

            history.RecordLanded(window.Handle, bounds);
        }

        motion.Request(new(window.Handle, window.VisualBounds, bounds, walls, options.ToFeelPreset(),
            SizeMode: DragSnapController.SizeModeFor(options,
                bounds.Width != window.VisualBounds.Width || bounds.Height != window.VisualBounds.Height)));
    }
}

/// <summary>ドラッグの吸着先を、復元の履歴の着地先として残してから移動する。</summary>
internal sealed class LandingRecorder(IMotionEngine motion, WindowRestoreHistory history) : IMotionEngine
{
    public void Request(MotionRequest request)
    {
        history.RecordLanded(request.Handle, request.Target);
        motion.Request(request);
    }

    public void Cancel(nint handle) => motion.Cancel(handle);
    public void CancelAll() => motion.CancelAll();
    public bool IsMoving(nint handle) => motion.IsMoving(handle);

    // 移動サービスの寿命は常駐本体が持つ。
    public void Dispose() { }
}
