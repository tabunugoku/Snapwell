using System.Collections.Concurrent;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Snapwell.App.Overlay;

/// <summary>公開 API だけで最前面を確認し、フォーカスを変えずに付け直す。</summary>
internal sealed unsafe class Win32OverlayZOrderApi : IOverlayZOrderApi, IDisposable
{
    private static readonly ConcurrentDictionary<nint, OverlayLayer> _overlays = new();
    private readonly HWND _window;
    private readonly OverlayLayer _layer;

    internal Win32OverlayZOrderApi(HWND window, OverlayLayer layer)
    {
        _window = window;
        _layer = layer;
        _overlays[(nint)window.Value] = layer;
    }

    public bool IsTopmost => HasTopmostStyle(_window);

    public bool HasWindowAbove
    {
        get
        {
            var above = PInvoke.GetWindow(_window, GET_WINDOW_CMD.GW_HWNDPREV);
            // 非表示の窓は遮蔽物としない。自分のオーバーレイは、Interactive の上の Preview だけを数える。
            // 他スレッドの破棄・並べ替えと競合しても、探索は最大 64 件で戻る。
            // 別の TOPMOST やタスクバーによる重なりからの回復は実機未確認。
            for (var count = 0; !above.IsNull && count < 64; count++)
            {
                OverlayLayer? layer = _overlays.TryGetValue((nint)above.Value, out var own) ? own : null;
                if (OverlayLayering.Obstructs(_layer, layer, PInvoke.IsWindowVisible(above)))
                {
                    return true;
                }

                above = PInvoke.GetWindow(above, GET_WINDOW_CMD.GW_HWNDPREV);
            }

            return false;
        }
    }

    public bool HasInteractiveBelow
    {
        get
        {
            if (_layer != OverlayLayer.Preview)
            {
                return false;
            }

            // 上方向の探索と同じく最大 64 件。条件は TryRaise の差し込み先と揃え、直せない逆転を数えない。
            var below = PInvoke.GetWindow(_window, GET_WINDOW_CMD.GW_HWNDNEXT);
            for (var count = 0; !below.IsNull && count < 64; count++)
            {
                if (_overlays.TryGetValue((nint)below.Value, out var layer) && layer == OverlayLayer.Interactive &&
                    IsShownTopmost((nint)below.Value))
                {
                    return true;
                }

                below = PInvoke.GetWindow(below, GET_WINDOW_CMD.GW_HWNDNEXT);
            }

            return false;
        }
    }

    /// <summary>移動・サイズ変更・活性化をせず、TOPMOST の帯で階層に合う位置へ戻す。</summary>
    public bool TryRaise() => OverlayLayering.Raise(_layer, _overlays, IsShownTopmost,
        // TOPMOST の窓の直下へ入れた Preview が TOPMOST のまま残ることは実機未確認。
        after => PInvoke.SetWindowPos(_window, new HWND((void*)after), 0, 0, 0, 0, SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE));

    /// <summary>破棄前に登録を外し、再利用された HWND を自分の窓と誤認しない。</summary>
    public void Dispose() => _overlays.TryRemove((nint)_window.Value, out _);

    private static bool IsShownTopmost(nint window) =>
        PInvoke.IsWindowVisible(new HWND((void*)window)) && HasTopmostStyle(new HWND((void*)window));

    private static bool HasTopmostStyle(HWND window) =>
        (PInvoke.GetWindowLong(window, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE) &
            (int)WINDOW_EX_STYLE.WS_EX_TOPMOST) != 0;
}
