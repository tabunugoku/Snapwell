namespace Snapwell.App.Overlay;

/// <summary>最前面の状態と、活性化しない Z オーダーの変更を分離する。</summary>
internal interface IOverlayZOrderApi
{
    bool IsTopmost { get; }
    bool HasWindowAbove { get; }

    /// <summary>Preview より下に表示中の Interactive があるか (階層の逆転)。Interactive 側では常に false。</summary>
    bool HasInteractiveBelow { get; }

    bool TryRaise();
}

/// <summary>自分のオーバーレイの重なりの階層。Interactive は常に Preview より前面に置く。</summary>
internal enum OverlayLayer
{
    Preview,
    Interactive,
}

/// <summary>階層どうしの遮蔽と配置の判定。Win32 に触れない。</summary>
internal static class OverlayLayering
{
    /// <summary><c>HWND_TOPMOST</c> と同じ値。</summary>
    internal const nint Topmost = -1;

    /// <summary>上にある窓を遮蔽物とするか。<paramref name="above"/> が null なら自分のオーバーレイではない。</summary>
    internal static bool Obstructs(OverlayLayer self, OverlayLayer? above, bool visible) =>
        visible && (above is null || (self == OverlayLayer.Interactive && above == OverlayLayer.Preview));

    /// <summary>Preview は表示中で最前面の Interactive の直下、それ以外は TOPMOST の先頭へ置く。</summary>
    internal static bool Raise(OverlayLayer self, IEnumerable<KeyValuePair<nint, OverlayLayer>> overlays,
        Func<nint, bool> isShownTopmost, Func<nint, bool> insertAfter)
    {
        if (self == OverlayLayer.Preview)
        {
            foreach (var (window, layer) in overlays)
            {
                if (layer == OverlayLayer.Interactive && isShownTopmost(window))
                {
                    // Interactive が複数なら最初の一つでよい。下に残った側は自分で先頭へ戻る。
                    // 直下に置けなければ (同時の破棄など) 先頭へ戻す。
                    return insertAfter(window) || insertAfter(Topmost);
                }
            }
        }

        return insertAfter(Topmost);
    }
}

/// <summary>表示開始時は必ず、更新時は脱落を検出した場合だけ最前面を付け直す。</summary>
internal sealed class OverlayZOrder(IOverlayZOrderApi api, long generation,
    Action<long, string, Exception?> diagnostic, Func<long>? milliseconds = null)
{
    private readonly Func<long> _milliseconds = milliseconds ?? (() => Environment.TickCount64);
    private bool _visible;
    private long? _retryAfter;
    private bool _unresolvedLogged;
    private bool _inversionStuck;

    /// <summary>描画 STA から呼び、通常の表示開始ではログを増やさない。</summary>
    internal void Show()
    {
        var starting = !_visible;
        _visible = true;
        var now = _milliseconds();
        var waiting = !starting && _retryAfter is { } retryAfter && now < retryAfter;

        try
        {
            // 逆転した Preview は自分より上に何も無く居座るので、ほかの理由の待ち中でも直す。
            if (waiting && (_inversionStuck || !api.HasInteractiveBelow))
            {
                return;
            }

            var reason = starting ? null : !api.IsTopmost ? "zorder-topmost-lost" :
                api.HasWindowAbove ? "zorder-window-above" :
                api.HasInteractiveBelow ? "zorder-inverted" : null;
            if (!starting && reason is null)
            {
                _unresolvedLogged = false;
                _inversionStuck = false;
                return;
            }

            if (!api.TryRaise())
            {
                // 失敗時の再試行で描画を圧迫しない。アニメーションの時間とは無関係。
                _inversionStuck = !starting && api.HasInteractiveBelow;
                _retryAfter = now + 250;
                return;
            }

            // 初回は、差し込み先を調べた後で別の STA がホイールを出し終えることがある。一度だけ確かめ直す。
            if (starting && api.HasInteractiveBelow && !api.TryRaise())
            {
                _inversionStuck = true;
                _retryAfter = now + 250;
                return;
            }

            // 通常の TOPMOST より上の層 (常に手前に表示など) は昇格しても残る。待ちを置き、ログは 1 回だけにする。
            _inversionStuck = reason is not null && api.HasInteractiveBelow;
            var unresolved = _inversionStuck || (reason is not null && api.HasWindowAbove);
            _retryAfter = unresolved ? now + 1000 : null;
            if (reason is not null && !(unresolved && _unresolvedLogged))
            {
                diagnostic(generation, unresolved ? reason + "-unresolved" : reason, null);
            }

            _unresolvedLogged = unresolved;
        }
        catch (Exception)
        {
            // 最前面の回復や診断の失敗で、常駐や描画スレッドを終了させない。
            _retryAfter = now + 250;
        }
    }

    /// <summary>次の表示を新しい表示開始として扱う。</summary>
    internal void Hide()
    {
        _visible = false;
        _retryAfter = null;
        _unresolvedLogged = false;
        _inversionStuck = false;
    }
}
