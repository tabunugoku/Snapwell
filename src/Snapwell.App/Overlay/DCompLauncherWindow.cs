using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Snapwell.Core.Geometry;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Snapwell.App.Overlay;

/// <summary>ランチャーを DirectComposition で出し、マウスの操作を受け取る最前面のウィンドウ。作った STA だけで使う。</summary>
[SupportedOSPlatform("windows10.0.22000")]
internal sealed unsafe class DCompLauncherWindow : ILauncherSurface, ILauncherSteps
{
    private const uint WakeMessage = 0x8003;
    private const string ClassName = "Snapwell.DCompLauncher";

    // 操作を受け取るので WS_EX_TRANSPARENT は付けない。WS_EX_LAYERED もないので、透明な画素でもクリックが抜けない。
    private const WINDOW_EX_STYLE Style = WINDOW_EX_STYLE.WS_EX_NOREDIRECTIONBITMAP | WINDOW_EX_STYLE.WS_EX_TOPMOST |
        WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | WINDOW_EX_STYLE.WS_EX_NOACTIVATE;

    [ThreadStatic]
    private static DCompLauncherWindow? _current;
    private readonly long _generation;
    private readonly Action<long, string, Exception?> _diagnostic;
    private readonly uint _threadId;
    private readonly HCURSOR _arrow;
    private readonly Win32OverlayZOrderApi _zOrderApi;
    private readonly OverlayZOrder _zOrder;
    private readonly DCompLauncherGraphics _graphics;
    private Exception? _callbackFailure;
    private HWND _window;
    private PixelRect _placed;
    private bool _visible;
    private bool _captured;
    private bool _warpReported;
    private uint _messageTimeMs;

    internal DCompLauncherWindow(long generation, Action<long, string, Exception?> diagnostic)
    {
        _generation = generation;
        _diagnostic = diagnostic;
        _threadId = PInvoke.GetCurrentThreadId();
        _arrow = PInvoke.LoadCursor(default, PInvoke.IDC_ARROW);
        if (_arrow.IsNull)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "矢印カーソルを読み込めない。");
        }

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

    public bool Show(LauncherFrame frame, Func<bool> isCurrent)
    {
        if (!PInvoke.IsWindow(_window))
        {
            throw new InvalidOperationException("オーバーレイのウィンドウが失われた。");
        }

        var shown = LauncherSequence.Show(this, frame, isCurrent);
        if (_graphics.IsWarp && !_warpReported)
        {
            _warpReported = true;
            _diagnostic(_generation, "warp", null);
        }

        return shown;
    }

    bool ILauncherSteps.IsOnScreen => _visible && _graphics.IsCommitted;

    void ILauncherSteps.Draw(LauncherFrame frame) => _graphics.Draw(frame);

    void ILauncherSteps.Present() => _graphics.Present();

    /// <summary>位置と寸法だけを変える。重なりの順は <see cref="OverlayZOrder"/> が決める。</summary>
    bool ILauncherSteps.Place(PixelRect bounds)
    {
        if (_placed == bounds)
        {
            return false;
        }

        if (!PInvoke.SetWindowPos(_window, default, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "オーバーレイを更新できない。");
        }

        _placed = bounds;
        return _visible;
    }

    void ILauncherSteps.Commit() => _graphics.Commit();

    void ILauncherSteps.Raise() => _zOrder.Show();

    void ILauncherSteps.Reveal()
    {
        PInvoke.ShowWindow(_window, SHOW_WINDOW_CMD.SW_SHOWNA);
        _visible = true;
    }

    bool ILauncherSteps.TryRecover(Exception exception)
    {
        if (!DCompZonePreviewGraphics.IsDeviceLost(exception))
        {
            return false;
        }

        _diagnostic(_generation, "device-lost", exception);
        _graphics.ReleaseDevices();
        return true;
    }

    /// <summary>隠すたびにデバイスまで手放し、常駐中のメモリーを増やさない。</summary>
    public void Hide()
    {
        // 先に印を消し、自分で放したキャプチャーを操作の終わりとして通知しない。
        _captured = false;
        if (PInvoke.GetCapture() == _window)
        {
            PInvoke.ReleaseCapture();
        }

        PInvoke.ShowWindow(_window, SHOW_WINDOW_CMD.SW_HIDE);
        _visible = false;
        // 隠れている間にモニターの構成が変わると OS が動かし得るので、次の表示では必ず置き直す。
        _placed = default;
        _zOrder.Hide();
        _graphics.ReleaseDevices();
    }

    public void Run(Func<bool> process)
    {
        // 起動中に届いた要求は起床通知を送れていないので、最初に一度だけ自分を起こす。
        Wake();
        while (true)
        {
            var result = PInvoke.GetMessage(out var message, default, 0, 0).Value;
            if (result < 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "オーバーレイのメッセージを取得できない。");
            }

            if (result == 0)
            {
                return;
            }

            _messageTimeMs = message.time;
            PInvoke.TranslateMessage(in message);
            PInvoke.DispatchMessage(in message);
            if (_callbackFailure is { } failure)
            {
                throw new InvalidOperationException("オーバーレイの入力処理に失敗した。", failure);
            }

            // 移動一件ごとには描かず、キューの起床通知まで入力をまとめる。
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
            // 他の操作でキャプチャーを失うと Up が届かない。選択の操作が終わらないよう、Up 相当を通知する。
            case 0x0215 when _captured: // WM_CAPTURECHANGED
                _captured = false;
                if (PInvoke.GetCursorPos(out var cursor))
                {
                    Pointer?.Invoke(new(OverlayPointerKind.Up, new(cursor.X, cursor.Y)));
                }

                return default;
            case 0x0201 or 0x0200 or 0x0202 or 0x0204: // WM_LBUTTONDOWN、WM_MOUSEMOVE、WM_LBUTTONUP、WM_RBUTTONDOWN
                HandlePointer(window, message, wParam, lParam);
                return default;
            default:
                return PInvoke.DefWindowProc(window, message, wParam, lParam);
        }
    }

    private void HandlePointer(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        // 負の座標のモニターでも、クライアント座標は符号つき 16 bit で届く。
        var client = new Vec2(unchecked((short)(long)lParam.Value), unchecked((short)((long)lParam.Value >> 16)));
        var origin = new System.Drawing.Point(0, 0);
        if (!PInvoke.ClientToScreen(window, ref origin))
        {
            return;
        }

        if (message == 0x0201)
        {
            PInvoke.SetCapture(window);
            _captured = true;
        }
        else if (message is 0x0202 or 0x0204)
        {
            _captured = false;
            PInvoke.ReleaseCapture();
        }

        var kind = message switch
        {
            0x0201 => OverlayPointerKind.Down,
            0x0202 => OverlayPointerKind.Up,
            0x0204 => OverlayPointerKind.RightDown,
            _ => OverlayPointerKind.Move,
        };
        Pointer?.Invoke(new(kind, OverlayCoordinates.ToScreen(client, new(origin.X, origin.Y)),
            ((nuint)wParam.Value & 0x0008) != 0, _messageTimeMs));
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
