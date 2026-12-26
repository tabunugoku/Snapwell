using Snapwell.Core.Geometry;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Snapwell.Platform.Windows;

/// <summary>フォーカスと Z 順序を維持する同期・非同期の Win32 移動。</summary>
public sealed class Win32WindowPositionApi : IWindowPositionApi
{
    private const SET_WINDOW_POS_FLAGS PlacementFlags =
        SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE;

    /// <summary>ShowWindow の戻り値は成功ではなく以前の表示状態なので再調査で確認する。</summary>
    public bool Restore(nint handle)
    {
        var window = new HWND(handle);
        // 最大化・最小化から通常の大きさと位置に戻し、アクティブにしない。実機未確認。
        PInvoke.ShowWindow(window, SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE);
        return PInvoke.IsWindow(window) && !PInvoke.IsZoomed(window) && !PInvoke.IsIconic(window);
    }

    /// <summary>SWP_ASYNCWINDOWPOS を付けず、位置だけなら SWP_NOSIZE を付ける。</summary>
    public bool SetBounds(nint handle, PixelRect bounds, bool positionOnly) =>
        PInvoke.SetWindowPos(new HWND(handle), default, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            GetPlacementFlags(positionOnly));

    internal static SET_WINDOW_POS_FLAGS GetPlacementFlags(bool positionOnly) =>
        PlacementFlags | (positionOnly ? SET_WINDOW_POS_FLAGS.SWP_NOSIZE : 0);

    /// <summary>位置とサイズを一度の SetWindowPos で送り、相手の反映を待たない。</summary>
    public bool SetBoundsAsync(nint handle, PixelRect bounds) =>
        PInvoke.SetWindowPos(new HWND(handle), default, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            GetAsyncPlacementFlags());

    internal static SET_WINDOW_POS_FLAGS GetAsyncPlacementFlags() =>
        PlacementFlags | SET_WINDOW_POS_FLAGS.SWP_ASYNCWINDOWPOS;

    /// <summary>ShowWindow の戻り値は以前の表示状態なので、最小化できたかは再調査で確認する。</summary>
    public bool Minimize(nint handle)
    {
        var window = new HWND(handle);
        if (!PInvoke.IsWindow(window))
        {
            return false;
        }

        // 応答しない相手では戻らないことがあるので、呼び出し側は専用のスレッドで呼ぶ。実機未確認。
        PInvoke.ShowWindow(window, SHOW_WINDOW_CMD.SW_MINIMIZE);
        return PInvoke.IsIconic(window);
    }

    /// <summary>位置・大きさ・フォーカスを変えずに、最前面の帯への出し入れを切り替える。</summary>
    public bool ToggleTopMost(nint handle)
    {
        var window = new HWND(handle);
        if (!PInvoke.IsWindow(window))
        {
            return false;
        }

        // 拡張スタイルは 32 bit の値なので、GetWindowLongPtr でなく GetWindowLong で足りる。
        var style = PInvoke.GetWindowLong(window, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        return PInvoke.SetWindowPos(window, new HWND(GetTopMostInsertAfter(style)), 0, 0, 0, 0, TopMostFlags);
    }

    // HWND_TOPMOST は -1、HWND_NOTOPMOST は -2。
    internal static nint GetTopMostInsertAfter(int extendedStyle) =>
        (extendedStyle & (int)WINDOW_EX_STYLE.WS_EX_TOPMOST) != 0 ? -2 : -1;

    internal const SET_WINDOW_POS_FLAGS TopMostFlags =
        SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE;

    /// <summary>同期の SendMessage を避け、WM_CLOSE を投函だけする。権限が高い相手には届かない。</summary>
    public bool CloseWindow(nint handle)
    {
        var window = new HWND(handle);
        // 無効なハンドル 0 への PostMessage は自分のスレッドへ届くので、先に確かめる。
        return PInvoke.IsWindow(window) && PInvoke.PostMessage(window, PInvoke.WM_CLOSE, default, default);
    }

    /// <summary>DeferWindowPos が失敗した場合は無効になったバッチを使わない。</summary>
    public bool ApplyBatch(IReadOnlyList<NativeWindowPlacement> placements, bool positionOnly)
    {
        // 準備の後に閉じたウィンドウ一つで、バッチ全体が無効にならないよう先に除く。
        var alive = placements.Where(placement => PInvoke.IsWindow(new HWND(placement.Handle))).ToList();
        if (alive.Count == 0)
        {
            return true;
        }

        var batch = PInvoke.BeginDeferWindowPos(alive.Count);
        if (batch.IsNull)
        {
            return false;
        }

        foreach (var placement in alive)
        {
            var bounds = placement.WindowBounds;
            batch = PInvoke.DeferWindowPos(batch, new HWND(placement.Handle), default,
                bounds.X, bounds.Y, bounds.Width, bounds.Height, GetPlacementFlags(positionOnly));
            if (batch.IsNull)
            {
                return false;
            }
        }

        return PInvoke.EndDeferWindowPos(batch);
    }
}
