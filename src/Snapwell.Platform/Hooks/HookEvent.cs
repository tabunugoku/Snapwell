namespace Snapwell.Platform.Hooks;

/// <summary>処理スレッドへ配送する入力イベント。</summary>
public abstract record HookEvent;

/// <summary>システムの移動・サイズ変更ループの開始。</summary>
public sealed record MoveSizeStarted(nint Handle) : HookEvent;

/// <summary>システムの移動・サイズ変更ループの終了。</summary>
public sealed record MoveSizeEnded(nint Handle, uint TimeMs) : HookEvent;

/// <summary>前面ウィンドウの変更。</summary>
public sealed record ForegroundChanged(nint Handle) : HookEvent;

/// <summary>トップレベルの候補が表示された通知。</summary>
public sealed record WindowShown(nint Handle) : HookEvent;

/// <summary>ウィンドウの破棄通知。</summary>
public sealed record WindowDestroyed(nint Handle) : HookEvent;

/// <summary>低レベルフックで区別するマウスボタン。</summary>
public enum MouseButtonKind
{
    Left,
    Right,
    Middle,
    X1,
    X2,
}

/// <summary>物理ピクセルの位置と OS の時刻を伴うマウスボタンの変更。</summary>
public sealed record MouseButton(MouseButtonKind Button, bool IsDown, int X, int Y, uint TimeMs) : HookEvent;

/// <summary>追跡中の物理ピクセルの位置と OS の時刻。</summary>
public sealed record MouseMoved(int X, int Y, uint TimeMs) : HookEvent;

/// <summary>抑止したマウスホイールの回転量 (上が正、1 目盛りは 120) と物理ピクセルの位置。</summary>
public sealed record MouseWheel(int Delta, int X, int Y, uint TimeMs) : HookEvent;

/// <summary>握りつぶした、ホイールを開く修飾キー＋右ボタンの押下と解放。位置は物理ピクセル。</summary>
/// <param name="Generation">押下を照合した起動設定の世代。解放と取り消しでは使わない。</param>
/// <param name="Cancelled">解放を受け取れなくなったホールドの取り消し。位置は持たない。</param>
public sealed record WheelTrigger(bool IsDown, int X, int Y, uint TimeMs, long Generation = 0,
    bool Cancelled = false) : HookEvent;

/// <summary>設定済みのホットキーとの一致。</summary>
public sealed record KeyChord(int Id) : HookEvent;
