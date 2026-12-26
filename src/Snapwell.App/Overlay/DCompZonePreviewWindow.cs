using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Snapwell.Core.Geometry;
using Snapwell.Core.Overlay;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Snapwell.App.Overlay;

/// <summary>区画プレビューを DirectComposition で出す、クリックを通す最前面のウィンドウ。作った STA だけで使う。</summary>
[SupportedOSPlatform("windows10.0.22000")]
internal sealed unsafe class DCompZonePreviewWindow : IZonePreviewSurface, IZonePreviewSteps
{
    private const uint WakeMessage = 0x8003;
    private const string ClassName = "Snapwell.DCompZonePreview";

    // WS_EX_TRANSPARENT だけではクリックが下へ抜けないので、WS_EX_LAYERED も必ず付ける (docs/SPIKES.md §8)。
    private const WINDOW_EX_STYLE Style = WINDOW_EX_STYLE.WS_EX_NOREDIRECTIONBITMAP | WINDOW_EX_STYLE.WS_EX_LAYERED |
        WINDOW_EX_STYLE.WS_EX_TOPMOST | WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | WINDOW_EX_STYLE.WS_EX_NOACTIVATE |
        WINDOW_EX_STYLE.WS_EX_TRANSPARENT;

    private readonly long _generation;
    private readonly Action<long, string, Exception?> _diagnostic;
    private readonly uint _threadId;
    private readonly Win32OverlayZOrderApi _zOrderApi;
    private readonly OverlayZOrder _zOrder;
    private readonly DCompZonePreviewGraphics _graphics;
    private HWND _window;
    private bool _warpReported;

    internal DCompZonePreviewWindow(long generation, Action<long, string, Exception?> diagnostic)
    {
        _generation = generation;
        _diagnostic = diagnostic;
        _threadId = PInvoke.GetCurrentThreadId();
        HINSTANCE module = new(PInvoke.GetModuleHandle(default(PCWSTR)).Value);
        fixed (char* name = ClassName)
        {
            var windowClass = new WNDCLASSW
            {
                lpfnWndProc = &WindowProcedure,
                hInstance = module,
                lpszClassName = name,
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

        _graphics = new(_window);
        _zOrderApi = new(_window, OverlayLayer.Preview);
        _zOrder = new(_zOrderApi, generation, diagnostic);
    }

    public void Show(ZonePreviewScene scene, Func<bool> isCurrent)
    {
        if (!PInvoke.IsWindow(_window))
        {
            throw new InvalidOperationException("オーバーレイのウィンドウが失われた。");
        }

        ZonePreviewSequence.Show(this, scene, isCurrent);
        if (_graphics.IsWarp && !_warpReported)
        {
            _warpReported = true;
            _diagnostic(_generation, "warp", null);
        }
    }

    void IZonePreviewSteps.Draw(ZonePreviewScene scene) => _graphics.Draw(scene);

    void IZonePreviewSteps.Present() => _graphics.Present();

    /// <summary>位置と寸法だけを変える。重なりの順は <see cref="OverlayZOrder"/> が決める。</summary>
    void IZonePreviewSteps.Place(PixelRect bounds)
    {
        if (!PInvoke.SetWindowPos(_window, default, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "オーバーレイを更新できない。");
        }
    }

    void IZonePreviewSteps.Commit() => _graphics.Commit();

    // 重なりは見せた後の Reveal で決める。SW_SHOWNA は非表示からの表示で先頭へ持ち上げることがある (実機未確認)。
    void IZonePreviewSteps.Raise()
    {
    }

    void IZonePreviewSteps.Reveal()
    {
        PInvoke.ShowWindow(_window, SHOW_WINDOW_CMD.SW_SHOWNA);
        _zOrder.Show();
    }

    bool IZonePreviewSteps.TryRecover(Exception exception)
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
        PInvoke.ShowWindow(_window, SHOW_WINDOW_CMD.SW_HIDE);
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

            PInvoke.TranslateMessage(in message);
            PInvoke.DispatchMessage(in message);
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
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT WindowProcedure(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
            case 0x0002: // WM_DESTROY
                PInvoke.PostQuitMessage(0);
                return default;
            case 0x0021: // WM_MOUSEACTIVATE
                return new(3); // MA_NOACTIVATE
            case 0x02E0: // WM_DPICHANGED。寸法は常に物理ピクセルで決めるので、推奨の矩形を使わない。
                return default;
            default:
                return PInvoke.DefWindowProc(window, message, wParam, lParam);
        }
    }
}
