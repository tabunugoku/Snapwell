using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Snapwell.App.Motion;
using Snapwell.Core.Geometry;
using Snapwell.Core.Physics;
using Snapwell.Core.Wheel;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Snapwell.App.Overlay;

/// <summary>出現・サブメニュー展開・ホバーのせり出しを臨界減衰のばねで進める。</summary>
internal sealed class WheelAnimator
{
    private const double Mass = 1;
    private const double Frequency = 5;
    private const double DampingRatio = 1;
    private ScalarSpring _appear = Create(1);
    private ScalarSpring _expand = Create(1);
    private ScalarSpring _pop = Create(1);
    private WheelSubmenu _submenu;
    private WheelAction _hover;
    private bool _visible;

    /// <summary>ばねが目標に届いていないか。false の間は描き直さない。</summary>
    internal bool IsAnimating => !(_appear.IsSettled && _expand.IsSettled && _pop.IsSettled);

    /// <summary>新しい表示内容に合わせて、ばねを始め直す。reduce なら目標の値で止める。</summary>
    internal void Update(WheelScene scene, bool reduce)
    {
        if (!_visible)
        {
            _appear = Create(reduce ? 1 : 0);
        }

        if (scene.Submenu != _submenu)
        {
            _submenu = scene.Submenu;
            _expand = Create(reduce || _submenu == WheelSubmenu.None ? 1 : 0);
        }

        if (scene.Hover != _hover)
        {
            _hover = scene.Hover;
            _pop = Create(reduce || _hover == WheelAction.None ? 1 : 0);
        }

        if (reduce)
        {
            _appear = Create(1);
            _expand = Create(1);
            _pop = Create(1);
        }

        _appear.Retarget(1);
        _expand.Retarget(1);
        _pop.Retarget(1);
        _visible = true;
    }

    internal void Advance(double seconds)
    {
        _appear.Advance(seconds);
        _expand.Advance(seconds);
        _pop.Advance(seconds);
    }

    /// <summary>次の表示を最初から始める。</summary>
    internal void Reset()
    {
        _visible = false;
        _submenu = WheelSubmenu.None;
        _hover = WheelAction.None;
        _appear = Create(1);
        _expand = Create(1);
        _pop = Create(1);
    }

    internal WheelScene Apply(WheelScene scene) =>
        scene with
        {
            AppearProgress = _appear.Position,
            SubmenuProgress = _expand.Position,
            HoverPopProgress = _pop.Position,
        };

    private static ScalarSpring Create(double position)
    {
        var spring = new ScalarSpring(Mass, Frequency, DampingRatio, 0.002, 0.02, position);
        spring.Retarget(1);
        return spring;
    }
}

/// <summary>ホイールを DirectComposition で出し、マウスの操作を受け取る最前面のウィンドウ。作った STA だけで使う。</summary>
[SupportedOSPlatform("windows10.0.22000")]
internal sealed unsafe class DCompWheelWindow : IWheelSurface
{
    private const uint WakeMessage = 0x8003;
    private const uint MouseLeaveMessage = 0x02A3;
    private const string ClassName = "Snapwell.DCompWheel";

    private const WINDOW_EX_STYLE Style = WINDOW_EX_STYLE.WS_EX_NOREDIRECTIONBITMAP | WINDOW_EX_STYLE.WS_EX_TOPMOST |
        WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | WINDOW_EX_STYLE.WS_EX_NOACTIVATE;

    [ThreadStatic]
    private static DCompWheelWindow? _current;
    private readonly IMotionPreference _preference;
    private readonly Action<long, string, Exception?> _diagnostic;
    private readonly long _generation;
    private readonly uint _threadId;
    private readonly HCURSOR _arrow;
    private readonly DCompWheelGraphics _graphics;
    private readonly Win32OverlayZOrderApi _zOrderApi;
    private readonly OverlayZOrder _zOrder;
    private readonly WheelAnimator _animator = new();
    private Exception? _callbackFailure;
    private HWND _window;
    private WheelScene? _scene;
    private PixelRect _placed;
    private long _frameStamp;
    private bool _tracking;
    private uint _messageTimeMs;

    internal DCompWheelWindow(long generation, IMotionPreference preference,
        Action<long, string, Exception?> diagnostic)
    {
        _generation = generation;
        _preference = preference;
        _diagnostic = diagnostic;
        _threadId = PInvoke.GetCurrentThreadId();
        _arrow = PInvoke.LoadCursor(default, PInvoke.IDC_ARROW);
        HINSTANCE module = new(PInvoke.GetModuleHandle(default(PCWSTR)).Value);
        fixed (char* name = ClassName)
        {
            var windowClass = new WNDCLASSW
            {
                lpfnWndProc = &WindowProcedure,
                hInstance = module,
                lpszClassName = name,
                hCursor = _arrow,
            };
            // 一時停止から戻ると、同じプロセスで作り直す。クラスはプロセス終了時に解放される。
            if (PInvoke.RegisterClass(in windowClass) == 0 && Marshal.GetLastWin32Error() != 1410)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "オーバーレイのクラスを登録できない。");
            }

            _window = PInvoke.CreateWindowEx(Style, name, name, WINDOW_STYLE.WS_POPUP, 0, 0, 0, 0, default, default,
                module, null);
        }

        if (_window.IsNull)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "オーバーレイを作れない。");
        }

        _current = this;
        _graphics = new(_window);
        _zOrderApi = new(_window, OverlayLayer.Interactive);
        _zOrder = new(_zOrderApi, generation, diagnostic);
    }

    public event Action<OverlayPointer>? Pointer;

    public void Show(WheelScene scene)
    {
        _scene = scene;
        _animator.Update(scene, _preference.ReduceMotion);
        _frameStamp = Stopwatch.GetTimestamp();
        var bounds = WheelArt.Bounds(scene);
        // 描いてから置いて見せる。古い絵が新しい位置に見えないようにする。
        Render();
        var flags = SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW;
        if (_placed == bounds)
        {
            flags |= SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE;
        }

        // 同時に出る区画プレビューより前に出すため、表示のたびに TOPMOST の先頭を指定する。
        var topmost = new HWND((void*)OverlayLayering.Topmost);
        if (!PInvoke.SetWindowPos(_window, topmost, bounds.X, bounds.Y, bounds.Width, bounds.Height, flags))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "オーバーレイを更新できない。");
        }

        _placed = bounds;
        // 見せた後に重なりを決め、同時に出る区画プレビューがホイールを見つけられるようにする。
        _zOrder.Show();
    }

    /// <summary>隠すたびにデバイスまで手放し、常駐中のメモリーを増やさない。</summary>
    public void Hide()
    {
        _scene = null;
        _animator.Reset();
        _tracking = false;
        PInvoke.ShowWindow(_window, SHOW_WINDOW_CMD.SW_HIDE);
        _zOrder.Hide();
        _placed = default;
        _graphics.ReleaseDevices();
    }

    private void Render()
    {
        if (_scene is not { } scene)
        {
            return;
        }

        try
        {
            _graphics.Draw(_animator.Apply(scene));
        }
        catch (Exception exception) when (DCompZonePreviewGraphics.IsDeviceLost(exception))
        {
            // 作り直しは 1 回だけにし、続けて失ったら呼び出し側が別の描画経路へ移る。
            _diagnostic(_generation, "device-lost", exception);
            _graphics.ReleaseDevices();
            _graphics.Draw(_animator.Apply(scene));
        }
    }

    private void Tick()
    {
        PInvoke.DwmFlush();
        var now = Stopwatch.GetTimestamp();
        _animator.Advance(Stopwatch.GetElapsedTime(_frameStamp, now).TotalSeconds);
        _frameStamp = now;
        Render();
    }

    public void Run(Func<bool> process)
    {
        // 起動中に届いた要求は起床通知を送れていないので、最初に一度だけ自分を起こす。
        Wake();
        while (true)
        {
            MSG message;
            // ばねが動いている間はメッセージを待たずに合成の周期で描き、止まったら待つだけにする。
            if (_scene is not null && _animator.IsAnimating)
            {
                if (!PInvoke.PeekMessage(out message, default, 0, 0, PEEK_MESSAGE_REMOVE_TYPE.PM_REMOVE))
                {
                    Tick();
                    continue;
                }

                if (message.message == 0x0012)
                {
                    return;
                }
            }
            else
            {
                var result = PInvoke.GetMessage(out message, default, 0, 0).Value;
                if (result < 0)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "オーバーレイのメッセージを取得できない。");
                }

                if (result == 0)
                {
                    return;
                }
            }

            _messageTimeMs = message.time;
            PInvoke.TranslateMessage(in message);
            PInvoke.DispatchMessage(in message);
            if (_callbackFailure is { } failure)
            {
                throw new InvalidOperationException("オーバーレイの入力処理に失敗した。", failure);
            }

            if (message.message == WakeMessage && !process())
            {
                return;
            }
        }
    }

    public void Wake()
    {
        if (!PInvoke.PostMessage(_window, WakeMessage, default, default))
        {
            var error = Marshal.GetLastWin32Error();
            // ウィンドウが失われても、メッセージ待ちを終了できるようにする。
            PInvoke.PostThreadMessage(_threadId, 0x0012, default, default);
            throw new Win32Exception(error, "オーバーレイの起床通知を送れない。");
        }
    }

    public void Dispose()
    {
        if (_window.IsNull)
        {
            return;
        }

        Hide();
        _zOrderApi.Dispose();
        PInvoke.DestroyWindow(_window);
        _window = default;
        _current = null;
    }

    private LRESULT HandleMessage(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
            case 0x0020: // WM_SETCURSOR
                PInvoke.SetCursor(_arrow);
                return new(1);
            case 0x0002: // WM_DESTROY
                PInvoke.PostQuitMessage(0);
                return default;
            case 0x0021: // WM_MOUSEACTIVATE
                return new(3); // MA_NOACTIVATE
            case 0x02E0: // WM_DPICHANGED。寸法は常に物理ピクセルで決めるので、推奨の矩形を使わない。
                return default;
            case MouseLeaveMessage:
                // 外へ出た後は移動が届かないので、最後の位置を伝えてホバーを外せるようにする。
                _tracking = false;
                if (PInvoke.GetCursorPos(out var cursor))
                {
                    Pointer?.Invoke(new(OverlayPointerKind.Move, new(cursor.X, cursor.Y), TimeMs: _messageTimeMs));
                }

                return default;
            case 0x0200 or 0x0201 or 0x0202 or 0x0204: // WM_MOUSEMOVE、WM_LBUTTONDOWN、WM_LBUTTONUP、WM_RBUTTONDOWN
                HandlePointer(window, message, lParam);
                return default;
            default:
                return PInvoke.DefWindowProc(window, message, wParam, lParam);
        }
    }

    private void HandlePointer(HWND window, uint message, LPARAM lParam)
    {
        // 負の座標のモニターでも、クライアント座標は符号つき 16 bit で届く。
        var client = new Vec2(unchecked((short)(long)lParam.Value), unchecked((short)((long)lParam.Value >> 16)));
        var origin = new System.Drawing.Point(0, 0);
        if (!PInvoke.ClientToScreen(window, ref origin))
        {
            return;
        }

        if (message == 0x0200 && !_tracking)
        {
            var track = new TRACKMOUSEEVENT
            {
                cbSize = (uint)sizeof(TRACKMOUSEEVENT),
                dwFlags = TRACKMOUSEEVENT_FLAGS.TME_LEAVE,
                hwndTrack = window,
            };
            _tracking = PInvoke.TrackMouseEvent(ref track);
        }

        var kind = message switch
        {
            0x0201 => OverlayPointerKind.Down,
            0x0202 => OverlayPointerKind.Up,
            0x0204 => OverlayPointerKind.RightDown,
            _ => OverlayPointerKind.Move,
        };
        Pointer?.Invoke(new(kind, OverlayCoordinates.ToScreen(client, new(origin.X, origin.Y)),
            TimeMs: _messageTimeMs));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT WindowProcedure(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        try
        {
            return _current?.HandleMessage(window, message, wParam, lParam) ??
                PInvoke.DefWindowProc(window, message, wParam, lParam);
        }
        catch (Exception exception)
        {
            // 越境を防いだ例外もループ側へ伝え、壊れた表示を生存扱いにしない。
            if (_current is { } current)
            {
                current._callbackFailure ??= exception;
                PInvoke.PostMessage(window, WakeMessage, default, default);
            }

            return PInvoke.DefWindowProc(window, message, wParam, lParam);
        }
    }
}
