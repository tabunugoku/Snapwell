using System.Diagnostics;
using Snapwell.App.Hotkeys;
using Snapwell.Core.Commands;
using Snapwell.Core.Geometry;
using Snapwell.Core.Layout;
using Snapwell.Core.Localization;
using Snapwell.Core.Overlay;
using Snapwell.Core.Settings;
using Snapwell.Core.Snapping;
using Snapwell.Core.Wheel;
using Snapwell.Platform.Hooks;
using Snapwell.Platform.Monitors;
using Snapwell.Platform.Windows;

namespace Snapwell.App.Overlay;

/// <summary>ホイールが呼び出す、ウィンドウの移動と整列の実行先。</summary>
internal sealed record WheelActions(Action<nint, PixelRect, PixelRect> Place,
    Action<nint, PixelRect, PixelRect> PlaceRestored, Action<WindowCommand> Run);

/// <summary>キー・ポインターの入力を直列化し、ホイールの対象と選択を所有する。</summary>
internal sealed class WheelController : IDisposable
{
    // ホイール 1 目盛りの回転量。高解像度のホイールは小さい値を分けて送るので、ためて数える。
    private const int WheelNotch = 120;
    // ホールドで「動かした」とみなす距離 (DIP)。クリックの手ぶれで実行しない。
    private const double HoldSlop = 8;

    private readonly object _gate = new();
    private readonly IWindowInspector _inspector;
    private readonly IMonitorSource _monitors;
    private readonly Func<PortableSettings> _settings;
    private readonly IWheelPresenter _presenter;
    private readonly IZonePreview _preview;
    private readonly WheelActions _actions;
    private readonly WindowRestoreHistory _history;
    private readonly Action<bool> _capture;
    private readonly Action<IReadOnlyList<HotkeyBinding>> _applyBindings;
    private readonly IReadOnlyList<HotkeyBinding> _normalBindings;
    private readonly IReadOnlyList<HotkeyBinding> _pausedBindings;
    private readonly IReadOnlyList<HotkeyBinding> _wheelBindings;
    private readonly WindowTargetResolver _targets;
    private readonly uint _ownProcessId;
    private readonly Func<Vec2?> _cursor;
    private readonly Func<OverlayTheme> _theme;
    private readonly Action<bool>? _trackPointer;
    // 右ボタンを離して決める開き方と、押した位置。
    private bool _holdRelease;
    private Vec2 _holdOrigin;
    private bool _open;
    private nint _target;
    private MonitorArea? _monitor;
    private Vec2 _center;
    private OverlayTheme _openTheme;
    private WheelAction _hover;
    private WheelSubmenu _submenu;
    private WheelSplitRatio _ratio;
    private bool _hubHovered;
    private bool _pressed;
    private int _wheelRemainder;
    private bool _enabled = true;
    private bool _disposed;

    internal WheelController(IWindowInspector inspector, IMonitorSource monitors, Func<PortableSettings> settings,
        IWheelPresenter presenter, IZonePreview preview, WheelActions actions, WindowRestoreHistory history,
        Action<bool> capture, Action<IReadOnlyList<HotkeyBinding>> applyBindings,
        IReadOnlyList<HotkeyBinding> normalBindings, uint ownProcessId, Func<Vec2?> cursor,
        Func<OverlayTheme>? theme = null, WindowTargetResolver? targets = null, Action<bool>? trackPointer = null)
    {
        _trackPointer = trackPointer;
        _inspector = inspector;
        _monitors = monitors;
        _settings = settings;
        _presenter = presenter;
        _preview = preview;
        _actions = actions;
        _history = history;
        _capture = capture;
        _applyBindings = applyBindings;
        _normalBindings = normalBindings;
        _pausedBindings = HotkeyBindingsBuilder.Paused(normalBindings);
        _wheelBindings = WheelInputBindings.Create(normalBindings);
        _targets = targets ?? new(new Win32ProcessNameSource(), settings, ownProcessId);
        _ownProcessId = ownProcessId;
        _cursor = cursor;
        _theme = theme ?? OverlayThemeSource.Read;
        presenter.Pointer += HandlePointer;
        presenter.Faulted += CloseIfUnavailable;
    }

    internal bool IsOpen
    {
        get { lock (_gate) { return _open; } }
    }

    internal WheelAction Hover
    {
        get { lock (_gate) { return _hover; } }
    }

    internal WheelSplitRatio Ratio
    {
        get { lock (_gate) { return _ratio; } }
    }

    /// <summary>前面ウィンドウを対象に、カーソルの位置へ開く。</summary>
    internal void Open()
    {
        lock (_gate)
        {
            if (!_disposed && _enabled && !_open)
            {
                OpenCore(null);
            }
        }
    }

    /// <summary>右ボタンを押した位置へ開き、離すまで追う。開いていれば閉じて開き直す。</summary>
    internal void OpenFromHold(Vec2 cursor, KeyModifiers held)
    {
        lock (_gate)
        {
            if (!_disposed && _enabled)
            {
                CloseCore();
                OpenCore((cursor, held));
            }
        }
    }

    /// <summary>ホールド中のポインターを追う。描画の領域の外へ出ても届く。</summary>
    internal void HandleGlobalMove(Vec2 position)
    {
        Guard(() =>
        {
            if (!_open || !_holdRelease)
            {
                return;
            }

            var hit = WheelLayout.HitTest(position, _center, _monitor!.Scale, _submenu);
            Select(hit.Action, hit.Submenu, hit.IsHub);
        });
    }

    /// <summary>解放を受け取れないホールドを、整列せずに閉じる。ホットキーで開いたホイールは残す。</summary>
    internal void CancelHold()
    {
        Guard(() =>
        {
            if (_holdRelease)
            {
                CloseCore();
            }
        });
    }

    /// <summary>右ボタンを離した位置で確定する。中心・選択なし・動かしていない場合は取り消す。</summary>
    internal void HandleTriggerRelease(Vec2 position)
    {
        Action? complete = null;
        Guard(() =>
        {
            if (!_holdRelease || !ValidateTargetCore())
            {
                return;
            }

            var hit = WheelLayout.HitTest(position, _center, _monitor!.Scale, _submenu);
            var dx = position.X - _holdOrigin.X;
            var dy = position.Y - _holdOrigin.Y;
            var slop = HoldSlop * _monitor.Scale;
            // 画面の端では中心を寄せるので、動かさずに離しても扇形に当たる。表示していない操作は実行しない。
            if (hit.Action != WheelAction.None && dx * dx + dy * dy > slop * slop)
            {
                Select(hit.Action, hit.Submenu);
                complete = Confirm(hit.Action);
            }

            // サブメニューの親の上で離したときも、ボタンを押していないホイールを残さない。
            CloseCore();
        });

        complete?.Invoke();
    }

    // ホールドでなければ現在のカーソルの位置へ開く。
    private void OpenCore((Vec2 Cursor, KeyModifiers Held)? hold)
    {
        var handle = _inspector.GetForegroundWindow();
        if (handle == 0 || !_inspector.TryInspect(handle, out var window) || !_targets.Resolve(window).IsTarget ||
            (hold?.Cursor ?? _cursor()) is not { } cursor)
        {
            return;
        }

        var areas = Areas();
        if (areas.Length == 0)
        {
            return;
        }

        _monitor = CommandPlanner.SelectMonitorAt(cursor, areas);
        _center = WheelLayout.ClampCenter(cursor, _monitor.WorkArea, _monitor.Scale);
        _openTheme = _theme();
        _target = handle;
        _hover = WheelAction.None;
        _submenu = WheelSubmenu.None;
        _ratio = WheelSplitRatio.OneHalf;
        _hubHovered = false;
        _pressed = false;
        _wheelRemainder = 0;
        _holdRelease = hold is not null;
        _holdOrigin = cursor;
        _open = true;
        try
        {
            if (_holdRelease)
            {
                _trackPointer?.Invoke(true);
            }

            _capture(true);
            _applyBindings(hold is { } held ? WithHeld(held.Held) : _wheelBindings);
            Draw();
        }
        catch
        {
            // 途中で失敗しても、ホイールの抑止とキーを残さない。
            CloseCore();
            throw;
        }
    }

    // 修飾キーを押したままの Esc や矢印が、OS やアプリのショートカットにならないようにする。
    // 照合は先勝ちなので、開閉やランチャーのキーを含む元の割り当てを前に置く。
    private IReadOnlyList<HotkeyBinding> WithHeld(KeyModifiers held) =>
    [
        .. _wheelBindings,
        .. _wheelBindings.Where(binding => WheelInputBindings.Contains(binding.Id))
            .Select(binding => binding with { Modifiers = binding.Modifiers | held }),
    ];

    /// <summary>ホイールの入力なら処理して true を返す。ランチャーを開くキーは閉じるだけにして false を返す。</summary>
    internal bool Handle(KeyChord chord)
    {
        Action? complete = null;
        var handled = Guard(() =>
        {
            if (!_open)
            {
                // 閉じた直後に届いたホイール専用のキーは、ほかの操作へ渡さない。
                return WheelInputBindings.Contains(chord.Id);
            }

            if (chord.Id == (int)WindowCommand.OpenWheel)
            {
                CloseCore();
                return true;
            }

            if (chord.Id == (int)WindowCommand.OpenLauncher)
            {
                CloseCore();
                return false;
            }

            if (!WheelInputBindings.Contains(chord.Id))
            {
                return false;
            }

            if (!ValidateTargetCore())
            {
                return true;
            }

            switch ((WheelInput)chord.Id)
            {
                case WheelInput.Cancel:
                    CloseCore();
                    break;
                case WheelInput.Accept:
                    complete = Confirm(_hover);
                    break;
                case WheelInput.Left:
                    Select(Arrow(_hover, WheelAction.LeftHalf), WheelSubmenu.None);
                    break;
                case WheelInput.Right:
                    Select(Arrow(_hover, WheelAction.RightHalf), WheelSubmenu.None);
                    break;
                case WheelInput.Up:
                    Select(Arrow(_hover, WheelAction.TopHalf), WheelSubmenu.None);
                    break;
                case WheelInput.Down:
                    Select(Arrow(_hover, WheelAction.BottomHalf), WheelSubmenu.None);
                    break;
                case WheelInput.Fill:
                    complete = Confirm(WheelAction.Fill);
                    break;
                case WheelInput.Center:
                    complete = Confirm(WheelAction.Center);
                    break;
                case WheelInput.Restore:
                    complete = Confirm(WheelAction.Restore);
                    break;
                case WheelInput.NextMonitor:
                    complete = Confirm(WheelAction.NextMonitor);
                    break;
                case WheelInput.Grow:
                    complete = Confirm(WheelAction.GrowUniform);
                    break;
                case WheelInput.Shrink:
                    complete = Confirm(WheelAction.ShrinkUniform);
                    break;
                case WheelInput.Thirds:
                    Select(_hover switch
                    {
                        WheelAction.LeftThird => WheelAction.CenterThird,
                        WheelAction.CenterThird => WheelAction.RightThird,
                        _ => WheelAction.LeftThird,
                    }, WheelSubmenu.Thirds);
                    break;
                case WheelInput.Layouts:
                    Select(_hover switch
                    {
                        WheelAction.ArrangeColumns => WheelAction.ArrangeRows,
                        WheelAction.ArrangeRows => WheelAction.ArrangeGrid,
                        WheelAction.ArrangeGrid => WheelAction.ArrangeMainAndStack,
                        _ => WheelAction.ArrangeColumns,
                    }, WheelSubmenu.DisplayLayouts);
                    break;
            }

            return true;
        });

        // 移動はこのロックを持たずに、ホットキーと同じ実行経路へ渡す。
        complete?.Invoke();
        return handled;
    }

    /// <summary>抑止して届いたホイールの回転で、半分の比率を切り替える。</summary>
    internal void HandleWheel(MouseWheel wheel)
    {
        Guard(() =>
        {
            if (!ValidateTargetCore() || !WheelLayout.UsesRatio(_hover))
            {
                return;
            }

            _wheelRemainder += wheel.Delta;
            var steps = _wheelRemainder / WheelNotch;
            _wheelRemainder -= steps * WheelNotch;
            var ratio = _ratio;
            for (var i = 0; i < Math.Abs(steps); i++)
            {
                ratio = WheelLayout.StepRatio(ratio, steps);
            }

            if (ratio != _ratio)
            {
                _ratio = ratio;
                Draw();
            }
        });
    }

    /// <summary>右クリックと、ホイールの外のクリックで閉じる。</summary>
    internal void HandleGlobalPointer(MouseButton button)
    {
        Guard(() =>
        {
            if (!_open || !button.IsDown)
            {
                return;
            }

            if (button.Button == MouseButtonKind.Right ||
                WheelLayout.HitTest(new(button.X, button.Y), _center, _monitor!.Scale, _submenu).IsOutside)
            {
                CloseCore();
            }
        });
    }

    internal void HandleForegroundChanged(ForegroundChanged foreground)
    {
        Guard(() =>
        {
            if (!_open || foreground.Handle == _target)
            {
                return;
            }

            // NOACTIVATE の前提が崩れても自分の表示では閉じない (実機未確認)。
            if (foreground.Handle != 0 && _inspector.TryInspect(foreground.Handle, out var window) &&
                window.ProcessId == _ownProcessId)
            {
                return;
            }

            CloseCore();
        });
    }

    /// <summary>対象の消失やモニター構成の変化で閉じる。</summary>
    internal void ValidateTarget()
    {
        Guard(() =>
        {
            ValidateTargetCore();
        });
    }

    internal void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _enabled = enabled;
            if (!enabled)
            {
                CloseCore();
            }
        }
    }

    internal void Close()
    {
        lock (_gate)
        {
            CloseCore();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            CloseCore();
            _disposed = true;
            _presenter.Pointer -= HandlePointer;
            _presenter.Faulted -= CloseIfUnavailable;
        }
    }

    private void HandlePointer(OverlayPointer pointer)
    {
        Action? complete = null;
        // 描画スレッドから呼ばれる。例外を返すと描画の経路まで失敗扱いになるので、閉じて記録にとどめる。
        try
        {
            Guard(() =>
            {
                if (!ValidateTargetCore())
                {
                    return;
                }

                var hit = WheelLayout.HitTest(pointer.Position, _center, _monitor!.Scale, _submenu);
                switch (pointer.Kind)
                {
                    case OverlayPointerKind.RightDown:
                        CloseCore();
                        break;
                    case OverlayPointerKind.Move:
                        Select(hit.Action, hit.Submenu, hit.IsHub);
                        break;
                    case OverlayPointerKind.Down:
                        Select(hit.Action, hit.Submenu, hit.IsHub);
                        _pressed = true;
                        break;
                    case OverlayPointerKind.Up when _pressed:
                        _pressed = false;
                        if (hit.IsHub || hit.IsOutside)
                        {
                            CloseCore();
                        }
                        else
                        {
                            Select(hit.Action, hit.Submenu);
                            complete = Confirm(hit.Action);
                        }

                        break;
                }
            });
        }
        catch (Exception exception)
        {
            Debug.WriteLine(exception);
        }

        complete?.Invoke();
    }

    // 例外で配送中の入力が捨てられても、ホイールの抑止と専用キーを残さない。
    private void Guard(Action action) => Guard(() =>
    {
        action();
        return true;
    });

    private T Guard<T>(Func<T> action)
    {
        lock (_gate)
        {
            try
            {
                return action();
            }
            catch
            {
                CloseCore();
                throw;
            }
        }
    }

    // 半分を選んだ状態で直交する矢印を押すと、その角の 1/4 にする。
    private static WheelAction Arrow(WheelAction current, WheelAction half) => (current, half) switch
    {
        (WheelAction.LeftHalf, WheelAction.TopHalf) or (WheelAction.TopHalf, WheelAction.LeftHalf) =>
            WheelAction.TopLeftQuarter,
        (WheelAction.RightHalf, WheelAction.TopHalf) or (WheelAction.TopHalf, WheelAction.RightHalf) =>
            WheelAction.TopRightQuarter,
        (WheelAction.LeftHalf, WheelAction.BottomHalf) or (WheelAction.BottomHalf, WheelAction.LeftHalf) =>
            WheelAction.BottomLeftQuarter,
        (WheelAction.RightHalf, WheelAction.BottomHalf) or (WheelAction.BottomHalf, WheelAction.RightHalf) =>
            WheelAction.BottomRightQuarter,
        _ => half,
    };

    private void Select(WheelAction action, WheelSubmenu submenu, bool hub = false)
    {
        if (action == _hover && submenu == _submenu && hub == _hubHovered)
        {
            return;
        }

        if (action != _hover)
        {
            _wheelRemainder = 0;
        }

        _hover = action;
        _submenu = submenu;
        _hubHovered = hub;
        Draw();
    }

    // サブメニューの親と余白は実行せず、開いたままにする。それ以外は閉じて、ロックの外で実行する処理を返す。
    private Action? Confirm(WheelAction action)
    {
        if (action is WheelAction.None or WheelAction.Thirds or WheelAction.DisplayLayouts)
        {
            return null;
        }

        var handle = _target;
        WindowCommand? arrange = action switch
        {
            WheelAction.ArrangeColumns => WindowCommand.ArrangeColumns,
            WheelAction.ArrangeRows => WindowCommand.ArrangeRows,
            WheelAction.ArrangeGrid => WindowCommand.ArrangeGrid,
            WheelAction.ArrangeMainAndStack => WindowCommand.ArrangeMainAndStack,
            _ => null,
        };
        if (arrange is { } command)
        {
            CloseCore();
            return () => _actions.Run(command);
        }

        var target = Target(action);
        var areas = Areas();
        CloseCore();
        if (target is not { } planned || areas.Length == 0)
        {
            return null;
        }

        // 計算の後にモニターが減ることがあるので、復元先は作業領域を選ぶのと同じ一覧で収め直す。
        var bounds = action == WheelAction.Restore ? FitToMonitors(planned, areas) : planned;
        var workArea = CommandPlanner.SelectMonitor(bounds, areas).WorkArea;
        if (action != WheelAction.Restore)
        {
            return () => _actions.Place(handle, bounds, workArea);
        }

        return _history.TryPopRestore(handle, out _)
            ? () => _actions.PlaceRestored(handle, bounds, workArea) : null;
    }

    // プレビューと実行で同じ矩形を使う。
    private PixelRect? Target(WheelAction action)
    {
        if (!_inspector.TryInspect(_target, out var window))
        {
            return null;
        }

        var areas = Areas();
        if (areas.Length == 0)
        {
            return null;
        }

        if (action == WheelAction.Restore)
        {
            return _history.TryPeek(_target, out var entry) ? FitToMonitors(entry.Bounds, areas) : null;
        }

        var options = _settings();
        var canResize = _targets.Resolve(window).CanResize;
        var current = window.VisualBounds;
        var monitor = CommandPlanner.SelectMonitor(current, areas);
        var plan = MonitorGridResolver.Plan(options, monitor.Id);
        var spacing = MonitorGridResolver.Spacing(options, monitor.Id);
        var fractions = action switch
        {
            WheelAction.TopLeftQuarter => (0, 0.5, 0, 0.5),
            WheelAction.TopRightQuarter => (0.5, 1, 0, 0.5),
            WheelAction.BottomLeftQuarter => (0, 0.5, 0.5, 1),
            WheelAction.BottomRightQuarter => (0.5, 1, 0.5, 1),
            _ => WheelLayout.Fractions(action, _ratio),
        };
        if (fractions is { } part)
        {
            return CommandPlanner.PlanFraction(current, canResize, areas, plan, spacing,
                part.X0, part.X1, part.Y0, part.Y1);
        }

        return action switch
        {
            WheelAction.Fill => Command(WindowCommand.Maximize),
            WheelAction.Center => Command(WindowCommand.CenterWindow),
            WheelAction.NextMonitor => Command(WindowCommand.NextMonitor),
            WheelAction.GrowUniform =>
                CommandPlanner.PlanUniformResize(current, canResize, areas, plan, spacing, 1),
            WheelAction.ShrinkUniform =>
                CommandPlanner.PlanUniformResize(current, canResize, areas, plan, spacing, -1),
            _ => null,
        };

        PixelRect? Command(WindowCommand command) =>
            MonitorGridResolver.PlanCommand(options, command, current, canResize, areas);
    }

    // 外したモニターの座標へは戻さない。作業領域の合計に収まらなければ、最寄りの作業領域の中へ寄せる。
    private static PixelRect FitToMonitors(PixelRect bounds, MonitorArea[] areas)
    {
        var covered = areas.Sum(monitor =>
        {
            var work = monitor.WorkArea;
            long width = Math.Max(0, Math.Min(bounds.Right, work.Right) - Math.Max(bounds.X, work.X));
            long height = Math.Max(0, Math.Min(bounds.Bottom, work.Bottom) - Math.Max(bounds.Y, work.Y));
            return width * height;
        });
        if (covered >= (long)bounds.Width * bounds.Height)
        {
            return bounds;
        }

        var area = CommandPlanner.SelectMonitor(bounds, areas).WorkArea;
        var fitted = (Width: Math.Min(bounds.Width, area.Width), Height: Math.Min(bounds.Height, area.Height));
        return new(Math.Clamp(bounds.X, area.X, area.Right - fitted.Width),
            Math.Clamp(bounds.Y, area.Y, area.Bottom - fitted.Height), fitted.Width, fitted.Height);
    }

    private MonitorArea[] Areas() => _monitors.GetMonitors().Select(monitor => monitor.ToMonitorArea()).ToArray();

    private bool ValidateTargetCore()
    {
        if (!_open)
        {
            return false;
        }

        if (!_presenter.IsAvailable || !_inspector.TryInspect(_target, out var window) ||
            !_targets.Resolve(window).IsTarget || !Areas().Contains(_monitor!))
        {
            CloseCore();
            return false;
        }

        return true;
    }

    private void Draw()
    {
        var target = _settings().ShowZonePreview && _hover != WheelAction.None ? Target(_hover) : null;
        if (target is { } bounds)
        {
            _preview.Show(bounds);
        }
        else
        {
            _preview.Hide();
        }

        var label = _hover != WheelAction.None || _hubHovered
            ? UiText.Current.Get($"Wheel.Action.{_hover}") : string.Empty;
        _presenter.Show(new WheelScene(_monitor!.WorkArea, _monitor.Scale, _center, _openTheme)
        {
            Hover = _hover,
            Submenu = _submenu,
            Ratio = _ratio,
            Label = label,
            Shortcut = Shortcut(_hover),
            ShowRatio = WheelLayout.UsesRatio(_hover),
        });
    }

    private static string Shortcut(WheelAction action) => action switch
    {
        WheelAction.TopHalf => "↑",
        WheelAction.BottomHalf => "↓",
        WheelAction.LeftHalf => "←",
        WheelAction.RightHalf => "→",
        WheelAction.TopLeftQuarter => "← ↑",
        WheelAction.TopRightQuarter => "→ ↑",
        WheelAction.BottomLeftQuarter => "← ↓",
        WheelAction.BottomRightQuarter => "→ ↓",
        WheelAction.Fill => "F",
        WheelAction.GrowUniform => "+",
        WheelAction.NextMonitor => "N",
        WheelAction.ShrinkUniform => "-",
        WheelAction.Center => "C",
        WheelAction.Restore => "Z",
        WheelAction.Thirds or WheelAction.LeftThird or WheelAction.CenterThird or WheelAction.RightThird => "T",
        WheelAction.DisplayLayouts or WheelAction.ArrangeColumns or WheelAction.ArrangeRows or
            WheelAction.ArrangeGrid or WheelAction.ArrangeMainAndStack => "L",
        _ => string.Empty,
    };

    private void CloseCore()
    {
        if (!_open)
        {
            return;
        }

        _open = false;
        _target = 0;
        _hover = WheelAction.None;
        _submenu = WheelSubmenu.None;
        _pressed = false;
        _holdRelease = false;
        // スクロールできないままにしないよう、抑止の解除を最初に行う。
        try
        {
            _capture(false);
        }
        finally
        {
            try
            {
                _trackPointer?.Invoke(false);
            }
            finally
            {
                try
                {
                    _applyBindings(_enabled ? _normalBindings : _pausedBindings);
                }
                finally
                {
                    _preview.Hide();
                    _presenter.Hide();
                }
            }
        }
    }

    private void CloseIfUnavailable()
    {
        lock (_gate)
        {
            if (!_presenter.IsAvailable)
            {
                CloseCore();
            }
        }
    }
}
