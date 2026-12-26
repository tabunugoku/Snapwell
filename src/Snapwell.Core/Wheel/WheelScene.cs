using Snapwell.Core.Geometry;
using Snapwell.Core.Overlay;

namespace Snapwell.Core.Wheel;

/// <summary>ホイールの 1 回分の描画に必要な値。進捗は 0 から 1、座標は物理ピクセル。</summary>
public sealed record WheelScene(PixelRect WorkArea, double Scale, Vec2 Center, OverlayTheme Theme)
{
    /// <summary>ホバー中の操作。</summary>
    public WheelAction Hover { get; init; }

    /// <summary>展開中のサブメニュー。</summary>
    public WheelSubmenu Submenu { get; init; }

    /// <summary>出現のばねの進捗。</summary>
    public double AppearProgress { get; init; } = 1;

    /// <summary>サブメニュー展開のばねの進捗。</summary>
    public double SubmenuProgress { get; init; } = 1;

    /// <summary>半分の配置に使う比率。</summary>
    public WheelSplitRatio Ratio { get; init; } = WheelSplitRatio.OneHalf;

    /// <summary>ホバー中の操作の表示名。</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>ホバー中の操作のキー表記。</summary>
    public string Shortcut { get; init; } = string.Empty;

    /// <summary>比率の選択肢を表示するか。</summary>
    public bool ShowRatio { get; init; }

    /// <summary>内リングの割り当て。上 (12 時) から時計回りの 8 区画。</summary>
    public IReadOnlyList<WheelAction> InnerSlots { get; init; } = WheelLayout.DefaultInnerSlots;

    /// <summary>外リングの割り当て。上 (12 時) から時計回りの 8 区画。</summary>
    public IReadOnlyList<WheelAction> OuterSlots { get; init; } = WheelLayout.DefaultOuterSlots;

    /// <summary>ホバー中の扇形がせり出すばねの進捗。ばねを持たない描画経路は、せり出した状態で描く。</summary>
    public double HoverPopProgress { get; init; } = 1;

    /// <summary>中心のキャンセル領域の上にあるか。</summary>
    public bool HubHovered { get; init; }
}
