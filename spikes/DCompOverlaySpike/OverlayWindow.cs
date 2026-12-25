using System.ComponentModel;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace DCompOverlaySpike;

/// <summary>フォーカスを奪わず、クリックを通す最前面のウィンドウ。作ったスレッドだけで使う。</summary>
internal sealed unsafe class OverlayWindow : IDisposable
{
    /// <summary>
    /// 必須の拡張スタイル。WS_EX_TRANSPARENT だけではクリックが透過しない (docs/SPIKES.md の 8) ため、
    /// 既定では WS_EX_LAYERED も足す。
    /// </summary>
    private const WINDOW_EX_STYLE RequiredStyle = WINDOW_EX_STYLE.WS_EX_NOREDIRECTIONBITMAP |
        WINDOW_EX_STYLE.WS_EX_TOPMOST | WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | WINDOW_EX_STYLE.WS_EX_NOACTIVATE |
        WINDOW_EX_STYLE.WS_EX_TRANSPARENT;

    private const string ClassName = "Snapwell.DCompOverlaySpike";

    public OverlayWindow(bool layered)
    {
        ExpectedStyle = RequiredStyle | (layered ? WINDOW_EX_STYLE.WS_EX_LAYERED : 0);
        HINSTANCE module = new(PInvoke.GetModuleHandle(default(PCWSTR)).Value);
        fixed (char* name = ClassName)
        {
            var windowClass = new WNDCLASSW
            {
                lpfnWndProc = &WindowProcedure,
                hInstance = module,
                lpszClassName = name,
            };
            if (PInvoke.RegisterClass(in windowClass) == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "ウィンドウ クラスを登録できない。");
            }

            Handle = PInvoke.CreateWindowEx(ExpectedStyle, name, name, WINDOW_STYLE.WS_POPUP,
                0, 0, 0, 0, default, default, module, null);
        }

        if (Handle.IsNull)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "ウィンドウを作れない。");
        }
    }

    public HWND Handle { get; private set; }

    /// <summary>この条件で付いているべき拡張スタイルの全体。</summary>
    public WINDOW_EX_STYLE ExpectedStyle { get; }

    /// <summary>位置と寸法を物理ピクセルで決める。表示とフォーカスは変えない。</summary>
    public void Place(Rectangle bounds)
    {
        if (!PInvoke.SetWindowPos(Handle, HWND.HWND_TOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "ウィンドウを置けない。");
        }
    }

    public void Show() => PInvoke.ShowWindow(Handle, SHOW_WINDOW_CMD.SW_SHOWNA);

    public void Hide() => PInvoke.ShowWindow(Handle, SHOW_WINDOW_CMD.SW_HIDE);

    /// <summary>届いているメッセージを、待たずにすべて処理する。</summary>
    public static void PumpMessages()
    {
        while (PInvoke.PeekMessage(out var message, default, 0, 0, PEEK_MESSAGE_REMOVE_TYPE.PM_REMOVE))
        {
            PInvoke.TranslateMessage(in message);
            PInvoke.DispatchMessage(in message);
        }
    }

    public void Dispose()
    {
        if (!Handle.IsNull)
        {
            PInvoke.DestroyWindow(Handle);
            Handle = default;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT WindowProcedure(HWND window, uint message, WPARAM wParam, LPARAM lParam) =>
        message == PInvoke.WM_MOUSEACTIVATE
            ? new((nint)PInvoke.MA_NOACTIVATE)
            : PInvoke.DefWindowProc(window, message, wParam, lParam);
}
