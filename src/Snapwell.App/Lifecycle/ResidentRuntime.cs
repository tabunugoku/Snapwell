using Snapwell.App.Dragging;
using Snapwell.App.Hotkeys;
using Snapwell.App.Motion;
using Snapwell.App.Overlay;
using Snapwell.Core.Commands;
using Snapwell.Core.Geometry;
using Snapwell.Core.Rules;
using Snapwell.Core.Settings;
using Snapwell.Platform.Hooks;
using Snapwell.Platform.Windows;

namespace Snapwell.App.Lifecycle;

/// <summary>配送中の入力と停止を直列化し、停止後に移動要求が残ることを防ぐ。</summary>
internal sealed class ResidentRuntime : IAppRuntime
{
    private readonly object _gate = new();
    private readonly DragSnapController _drag;
    private readonly HotkeyCommandExecutor _hotkeys;
    private readonly IMotionEngine _motion;
    private readonly IReadOnlyList<HotkeyBinding> _bindings;
    private readonly IReadOnlyList<HotkeyBinding> _paused;
    private readonly Action<IReadOnlyList<HotkeyBinding>> _applyBindings;
    private readonly LauncherController? _launcher;
    private readonly ForegroundTargetTracker? _foregroundTargets;
    private readonly IZonePreview? _preview;
    private readonly Action<bool>? _setOverlayEnabled;
    private readonly IReadOnlyList<IDisposable>? _overlays;
    private readonly CornerWindowController? _corners;
    private readonly ResizeSnapController? _resize;
    private readonly Action<WindowRule[]>? _updateWindowRules;
    private readonly WheelController? _wheel;
    private readonly Action<KeyModifiers>? _setWheelTrigger;
    private readonly KeyModifiers _wheelTrigger;
    private readonly Func<long>? _wheelGeneration;
    private bool _disposed;
    private bool _enabled = true;

    internal ResidentRuntime(DragSnapController drag, HotkeyCommandExecutor hotkeys,
        IMotionEngine motion, IReadOnlyList<HotkeyBinding> bindings,
        Action<IReadOnlyList<HotkeyBinding>> applyBindings, LauncherController? launcher = null,
        IZonePreview? preview = null, Action<bool>? setOverlayEnabled = null,
        IReadOnlyList<IDisposable>? overlays = null,
        ForegroundTargetTracker? foregroundTargets = null, CornerWindowController? corners = null,
        ResizeSnapController? resize = null, Action<WindowRule[]>? updateWindowRules = null,
        WheelController? wheel = null, Action<KeyModifiers>? setWheelTrigger = null,
        KeyModifiers wheelTrigger = KeyModifiers.None, Func<long>? wheelGeneration = null)
    {
        _setWheelTrigger = setWheelTrigger;
        _wheelTrigger = wheelTrigger;
        _wheelGeneration = wheelGeneration;
        _drag = drag;
        _hotkeys = hotkeys;
        _motion = motion;
        _bindings = bindings;
        _paused = HotkeyBindingsBuilder.Paused(bindings);
        _applyBindings = applyBindings;
        _launcher = launcher;
        _foregroundTargets = launcher is null ? null : foregroundTargets ??
            new ForegroundTargetTracker(new Win32WindowInspector(), (uint)Environment.ProcessId);
        _preview = preview;
        _setOverlayEnabled = setOverlayEnabled;
        _overlays = overlays;
        _corners = corners;
        _resize = resize;
        _updateWindowRules = updateWindowRules;
        _wheel = wheel;
    }

    /// <summary>ホイールを開くマウスの設定を、フックが照合する修飾キーにする。</summary>
    internal static KeyModifiers TriggerModifiers(WheelMouseTrigger trigger) => trigger switch
    {
        WheelMouseTrigger.Alt => KeyModifiers.Alt,
        WheelMouseTrigger.CtrlAlt => KeyModifiers.Control | KeyModifiers.Alt,
        WheelMouseTrigger.ShiftAlt => KeyModifiers.Shift | KeyModifiers.Alt,
        _ => KeyModifiers.None,
    };

    private bool IsOverlayOpen => _launcher?.IsOpen == true || _wheel?.IsOpen == true;

    /// <summary>操作開始時の判定を保ったまま、次の操作と表示中のウィンドウの角へ反映する。</summary>
    public bool TryUpdateWindowRules(WindowRule[] rules)
    {
        lock (_gate)
        {
            if (_disposed || _updateWindowRules is null)
            {
                return false;
            }

            _updateWindowRules(rules);
            _wheel?.Close();
            _launcher?.Close();
            _corners?.SetEnabled(_enabled);
            return true;
        }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _enabled = enabled;
            _corners?.SetEnabled(enabled);
            // ホイールが戻すキーを、ランチャー側の割り当てで最後に上書きする。
            _wheel?.SetEnabled(enabled);
            // 一時停止中は、ほかのアプリの修飾キー＋右クリックを奪わない。
            _setWheelTrigger?.Invoke(enabled && _wheel is not null ? _wheelTrigger : KeyModifiers.None);
            _launcher?.SetEnabled(enabled);
            _drag.Enabled = enabled && !IsOverlayOpen;
            if (!enabled)
            {
                _resize?.Cancel();
                _preview?.Hide();
            }

            _setOverlayEnabled?.Invoke(enabled);
            // 一時停止中にキーを握りつぶすと、ほかのアプリの操作を奪う。再開のキーだけを残す。
            if (_launcher is null)
            {
                _applyBindings(enabled ? _bindings : _paused);
            }
        }
    }

    public void Handle(HookEvent value)
    {
        // 他プロセスの調査は遅いことがあるため、入力の配送を止めるロックの外で記録する。
        if (value is ForegroundChanged recorded)
        {
            _foregroundTargets?.Record(recorded.Handle);
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _launcher?.ValidateTarget();
            // ホールド中の移動は高頻度なので、対象とモニターの確認はほかの入力で行う。
            if (value is not MouseMoved)
            {
                _wheel?.ValidateTarget();
            }

            _corners?.Handle(value);
            if (value is KeyChord chord)
            {
                if (chord.Id == (int)WindowCommand.ToggleEnabled)
                {
                    _wheel?.Close();
                    _launcher?.Close();
                }

                if (_wheel?.Handle(chord) != true)
                {
                    // ランチャーとホイールは同時に開かない。
                    if (chord.Id == (int)WindowCommand.OpenWheel)
                    {
                        _launcher?.Close();
                    }

                    if (_launcher?.Handle(chord) != true &&
                        ((_enabled && _launcher?.IsOpen != true) || chord.Id == (int)WindowCommand.ToggleEnabled))
                    {
                        _hotkeys.Handle(chord);
                    }
                }
            }
            else
            {
                if (value is MouseButton button)
                {
                    _launcher?.HandleGlobalPointer(button);
                    _wheel?.HandleGlobalPointer(button);
                }
                else if (value is WheelTrigger trigger)
                {
                    HandleWheelTrigger(trigger);
                }
                else if (value is MouseMoved moved)
                {
                    _wheel?.HandleGlobalMove(new(moved.X, moved.Y));
                }
                else if (value is MouseWheel wheel)
                {
                    _wheel?.HandleWheel(wheel);
                }
                else if (value is MoveSizeStarted start)
                {
                    // 別のドラッグへ操作を返し、ランチャーとプレビューを同時に表示しない。
                    _wheel?.Close();
                    _launcher?.Close();
                    _hotkeys.RememberBeforeDrag(start.Handle);
                }
                else if (value is ForegroundChanged foreground)
                {
                    _launcher?.HandleForegroundChanged(foreground);
                    _wheel?.HandleForegroundChanged(foreground);
                }
                else if (value is WindowDestroyed destroyed)
                {
                    _hotkeys.Forget(destroyed.Handle);
                }

                var dragAllowed = _enabled && !IsOverlayOpen;
                _drag.Enabled = dragAllowed;
                _drag.Handle(value);

                _resize?.Handle(value, dragAllowed);
            }

            _drag.Enabled = _enabled && !IsOverlayOpen;
            if (_launcher?.IsOpen == true)
            {
                _resize?.Cancel();
                _preview?.Hide();
            }
            else if (_wheel?.IsOpen == true)
            {
                // ホイールは区画プレビューを使うので、消さない。
                _resize?.Cancel();
            }
        }
    }

    private void HandleWheelTrigger(WheelTrigger trigger)
    {
        var position = new Vec2(trigger.X, trigger.Y);
        if (trigger.Cancelled)
        {
            _wheel?.CancelHold();
        }
        else if (!trigger.IsDown)
        {
            _wheel?.HandleTriggerRelease(position);
        }
        // 配送を待つ間に起動設定が変わった押下は捨てる。抑止と解放の消費はフック側で済んでいる。
        else if (_enabled && _wheel is not null && _wheelTrigger != KeyModifiers.None &&
            trigger.Generation == (_wheelGeneration?.Invoke() ?? 0))
        {
            _launcher?.Close();
            _preview?.Hide();
            _wheel.OpenFromHold(position, _wheelTrigger);
        }
    }

    /// <summary>入力配送と停止に対して直列化し、カーソルのモニターを整列する。</summary>
    public void ArrangeCurrentMonitor()
    {
        lock (_gate)
        {
            if (_disposed || !_enabled)
            {
                return;
            }

            _wheel?.Close();
            _launcher?.Close();
            _preview?.Hide();
            _hotkeys.ArrangeCurrentMonitor();
        }
    }

    /// <summary>入力配送と停止に対して直列化し、指定した対象でランチャーを開く。</summary>
    public void OpenLauncher(nint target, uint ignorePointerUpToMs)
    {
        lock (_gate)
        {
            if (_disposed || !_enabled || _launcher is null || _launcher.IsOpen)
            {
                return;
            }

            _wheel?.Close();
            _preview?.Hide();
            _launcher.Open(_foregroundTargets!.Resolve(target), ignorePointerUpToMs);
            if (_launcher.IsOpen)
            {
                _resize?.Cancel();
                _drag.Enabled = false;
            }
        }
    }

    public void CancelAll() => _motion.CancelAll();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _setWheelTrigger?.Invoke(KeyModifiers.None);
            _resize?.Cancel();
            _corners?.SetEnabled(false);
            _hotkeys.Stop();
            _applyBindings([]);
            _wheel?.Dispose();
            _launcher?.Dispose();
            _drag.Enabled = false;
            _preview?.Hide();
            // Close による割り当ての復帰も解除してから、描画と移動のスレッドを止める。
            _applyBindings([]);
            _setOverlayEnabled?.Invoke(false);
            if (_overlays is not null)
            {
                foreach (var overlay in _overlays)
                {
                    overlay.Dispose();
                }
            }

            _motion.Dispose();
        }
    }
}
