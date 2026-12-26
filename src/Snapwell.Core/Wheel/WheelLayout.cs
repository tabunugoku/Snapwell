using Snapwell.Core.Geometry;

namespace Snapwell.Core.Wheel;

/// <summary>スナップホイールの区画に割り当てる操作。</summary>
public enum WheelAction
{
    None,
    TopHalf, TopRightQuarter, RightHalf, BottomRightQuarter,
    BottomHalf, BottomLeftQuarter, LeftHalf, TopLeftQuarter,
    Fill, GrowUniform, NextMonitor, ShrinkUniform, Center, Restore, Thirds, DisplayLayouts,
    LeftThird, CenterThird, RightThird,
    ArrangeColumns, ArrangeRows, ArrangeGrid, ArrangeMainAndStack,
    // 設定ファイルには名前で保存するが、既存の値の順は変えず末尾に足す。
    SnapAdjacentLeft, SnapAdjacentRight, SnapAdjacentUp, SnapAdjacentDown,
    PreviousMonitor, ArrangeAllMonitors, CenterKeepSize, OpenLauncher,
    LeftTwoThirds, RightTwoThirds, ToggleTopMost, Minimize, CloseWindow,
}

/// <summary>扇状に展開するサブメニュー。</summary>
public enum WheelSubmenu { None, Thirds, DisplayLayouts }

/// <summary>左右・上下の半分に適用する、指定した辺の側の割合。</summary>
public enum WheelSplitRatio { OneThird, OneHalf, TwoThirds }

/// <summary>ヒットテストの結果。Submenu は次に展開しておくサブメニュー、IsBlank は空きスロットの上。</summary>
public readonly record struct WheelHit(WheelAction Action, WheelSubmenu Submenu, bool IsHub, bool IsOutside,
    bool IsBlank = false);

/// <summary>描画に使う扇形。角度は画面座標の度 (右が 0、下が 90)、半径は論理 DIP。</summary>
public readonly record struct WheelSectorShape(WheelAction Action, double InnerRadius, double OuterRadius,
    double StartDegrees, double SweepDegrees);

/// <summary>ホイールの寸法・極座標の判定・画面端の調整。長さは論理 DIP、座標は物理ピクセル。</summary>
public static class WheelLayout
{
    /// <summary>中心のキャンセル領域の半径。</summary>
    public const double HubRadius = 34;
    /// <summary>内リングの内側の半径。</summary>
    public const double InnerStart = 38;
    /// <summary>内リングの外側の半径。</summary>
    public const double InnerEnd = 96;
    /// <summary>外リングの内側の半径。</summary>
    public const double OuterStart = 100;
    /// <summary>外リングの外側の半径。</summary>
    public const double OuterEnd = 152;
    /// <summary>サブリングの内側の半径。</summary>
    public const double SubStart = 156;
    /// <summary>サブリングの外側の半径。</summary>
    public const double SubEnd = 208;
    /// <summary>外リングの下端からラベルまでの間隔。</summary>
    public const double LabelOffset = 12;
    /// <summary>ラベルの高さ。</summary>
    public const double LabelHeight = 30;
    /// <summary>ラベルの幅の上限。</summary>
    public const double LabelWidth = 340;
    /// <summary>中心から描画範囲の端まで。サブリングとラベルを含み、縁の線の分を足す。</summary>
    public const double Extent = SubEnd + 4;

    /// <summary>内リングと外リングそれぞれの区画の数。</summary>
    public const int SlotCount = 8;

    private const double SectorDegrees = 45;
    private const double SubSectorDegrees = 30;
    // 親からサブリングへ斜めに移るときに閉じないための角度の余裕。
    private const double HysteresisDegrees = 10;
    // 境界ちょうどの角度が浮動小数点の誤差で前の区画に落ちないようにする。
    private const double AngleEpsilon = 1e-9;

    /// <summary>内リングの既定の割り当て。上 (12 時) から時計回り。</summary>
    public static IReadOnlyList<WheelAction> DefaultInnerSlots { get; } = Array.AsReadOnly(new[]
    {
        WheelAction.TopHalf, WheelAction.TopRightQuarter, WheelAction.RightHalf, WheelAction.BottomRightQuarter,
        WheelAction.BottomHalf, WheelAction.BottomLeftQuarter, WheelAction.LeftHalf, WheelAction.TopLeftQuarter,
    });

    /// <summary>外リングの既定の割り当て。上 (12 時) から時計回り。</summary>
    public static IReadOnlyList<WheelAction> DefaultOuterSlots { get; } = Array.AsReadOnly(new[]
    {
        WheelAction.Fill, WheelAction.GrowUniform, WheelAction.NextMonitor, WheelAction.ShrinkUniform,
        WheelAction.Center, WheelAction.Restore, WheelAction.Thirds, WheelAction.DisplayLayouts,
    });

    /// <summary>区画に割り当てられる操作。設定画面に出す順で、None は空きスロット。</summary>
    public static IReadOnlyList<WheelAction> AssignableActions { get; } = Array.AsReadOnly(new[]
    {
        WheelAction.None,
        WheelAction.LeftHalf, WheelAction.RightHalf, WheelAction.TopHalf, WheelAction.BottomHalf,
        WheelAction.TopLeftQuarter, WheelAction.TopRightQuarter, WheelAction.BottomLeftQuarter,
        WheelAction.BottomRightQuarter,
        WheelAction.LeftThird, WheelAction.CenterThird, WheelAction.RightThird,
        WheelAction.LeftTwoThirds, WheelAction.RightTwoThirds, WheelAction.Thirds,
        WheelAction.Fill, WheelAction.Center, WheelAction.CenterKeepSize, WheelAction.GrowUniform,
        WheelAction.ShrinkUniform, WheelAction.Restore,
        WheelAction.SnapAdjacentLeft, WheelAction.SnapAdjacentRight, WheelAction.SnapAdjacentUp,
        WheelAction.SnapAdjacentDown, WheelAction.NextMonitor, WheelAction.PreviousMonitor,
        WheelAction.DisplayLayouts, WheelAction.ArrangeColumns, WheelAction.ArrangeRows, WheelAction.ArrangeGrid,
        WheelAction.ArrangeMainAndStack, WheelAction.ArrangeAllMonitors,
        WheelAction.ToggleTopMost, WheelAction.Minimize, WheelAction.CloseWindow, WheelAction.OpenLauncher,
    });

    private static readonly WheelAction[] _layouts =
    [
        WheelAction.ArrangeColumns, WheelAction.ArrangeRows, WheelAction.ArrangeGrid,
        WheelAction.ArrangeMainAndStack,
    ];

    /// <summary>操作の表示名のキー。空きスロットは、中心のキャンセルとは別の名前にする。</summary>
    public static string TextKey(WheelAction action) =>
        action == WheelAction.None ? "Wheel.Action.Empty" : $"Wheel.Action.{action}";

    /// <summary>
    /// 保存された割り当てを 8 区画に整える。足りない区画と未知の値は既定値にする。
    /// サブメニューの親は、内リングには置けず、外リングでは同じものを 1 つにして残りを空きにする
    /// (展開する角度が 1 つに決まらないため)。
    /// </summary>
    public static WheelAction[] NormalizeSlots(IReadOnlyList<WheelAction>? slots, bool outer)
    {
        var defaults = outer ? DefaultOuterSlots : DefaultInnerSlots;
        var result = new WheelAction[SlotCount];
        for (var i = 0; i < SlotCount; i++)
        {
            var action = slots is not null && i < slots.Count && Enum.IsDefined(slots[i]) ? slots[i] : defaults[i];
            var parent = action is WheelAction.Thirds or WheelAction.DisplayLayouts;
            result[i] = parent && (!outer || Array.IndexOf(result, action, 0, i) >= 0) ? WheelAction.None : action;
        }

        return result;
    }

    /// <summary>サブリングを展開する角度 (親の区画の中心)。親が外リングになければ null。</summary>
    public static double? SubmenuDegrees(WheelSubmenu submenu, IReadOnlyList<WheelAction>? outer = null)
    {
        if (submenu == WheelSubmenu.None)
        {
            return null;
        }

        var parent = submenu == WheelSubmenu.Thirds ? WheelAction.Thirds : WheelAction.DisplayLayouts;
        var slots = outer ?? DefaultOuterSlots;
        for (var i = 0; i < slots.Count; i++)
        {
            if (slots[i] == parent)
            {
                return -90 + i * SectorDegrees;
            }
        }

        return null;
    }

    /// <summary>内リング・外リングと、展開中のサブリングの扇形を返す。</summary>
    public static IReadOnlyList<WheelSectorShape> Sectors(WheelSubmenu submenu,
        IReadOnlyList<WheelAction>? inner = null, IReadOnlyList<WheelAction>? outer = null)
    {
        inner ??= DefaultInnerSlots;
        outer ??= DefaultOuterSlots;
        var shapes = new List<WheelSectorShape>(20);
        for (var i = 0; i < SlotCount; i++)
        {
            var start = -90 - SectorDegrees / 2 + i * SectorDegrees;
            shapes.Add(new(inner[i], InnerStart, InnerEnd, start, SectorDegrees));
            shapes.Add(new(outer[i], OuterStart, OuterEnd, start, SectorDegrees));
        }

        if (SubmenuDegrees(submenu, outer) is { } parent)
        {
            var children = Children(submenu, parent);
            var start = parent - children.Length * SubSectorDegrees / 2;
            for (var i = 0; i < children.Length; i++)
            {
                shapes.Add(new(children[i], SubStart, SubEnd, start + i * SubSectorDegrees, SubSectorDegrees));
            }
        }

        return shapes;
    }

    /// <summary>点が指す操作と、次に展開しておくサブメニューを返す。</summary>
    public static WheelHit HitTest(Vec2 point, Vec2 center, double scale, WheelSubmenu open,
        IReadOnlyList<WheelAction>? inner = null, IReadOnlyList<WheelAction>? outer = null)
    {
        inner ??= DefaultInnerSlots;
        outer ??= DefaultOuterSlots;
        var dx = (point.X - center.X) / scale;
        var dy = (point.Y - center.Y) / scale;
        var radius = Math.Sqrt(dx * dx + dy * dy);
        if (radius <= HubRadius)
        {
            return new(WheelAction.None, WheelSubmenu.None, true, false);
        }

        var degrees = Math.Atan2(dy, dx) * 180 / Math.PI;
        if (radius < InnerStart)
        {
            return new(WheelAction.None, open, false, false);
        }

        if (radius <= InnerEnd)
        {
            var slot = inner[SectorIndex(degrees)];
            return new(slot, WheelSubmenu.None, false, false, slot == WheelAction.None);
        }

        if (radius < OuterStart)
        {
            return new(WheelAction.None, open, false, false);
        }

        var parent = SubmenuDegrees(open, outer);
        if (radius <= OuterEnd)
        {
            if (parent is { } held && Math.Abs(Difference(degrees, held)) <= SectorDegrees / 2 + HysteresisDegrees)
            {
                return new(open == WheelSubmenu.Thirds ? WheelAction.Thirds : WheelAction.DisplayLayouts,
                    open, false, false);
            }

            var action = outer[SectorIndex(degrees)];
            var submenu = action switch
            {
                WheelAction.Thirds => WheelSubmenu.Thirds,
                WheelAction.DisplayLayouts => WheelSubmenu.DisplayLayouts,
                _ => WheelSubmenu.None,
            };
            return new(action, submenu, false, false, action == WheelAction.None);
        }

        var outside = radius > SubEnd;
        if (parent is not { } angle)
        {
            return new(WheelAction.None, WheelSubmenu.None, false, true);
        }

        var children = Children(open, angle);
        var half = children.Length * SubSectorDegrees / 2;
        var offset = Difference(degrees, angle);
        if (Math.Abs(offset) > half + HysteresisDegrees)
        {
            return new(WheelAction.None, WheelSubmenu.None, false, true);
        }

        if (radius < SubStart || outside)
        {
            return new(WheelAction.None, open, false, outside);
        }

        var index = Math.Clamp((int)Math.Floor((offset + half + AngleEpsilon) / SubSectorDegrees),
            0, children.Length - 1);
        return new(children[index], open, false, false);
    }

    /// <summary>ホイール全体が作業領域に収まる中心を返す。収まらない向きは作業領域の中央にする。</summary>
    public static Vec2 ClampCenter(Vec2 cursor, PixelRect workArea, double scale)
    {
        var extent = Math.Ceiling(Extent * scale);
        return new(Clamp(cursor.X, workArea.X, workArea.Width, extent),
            Clamp(cursor.Y, workArea.Y, workArea.Height, extent));
    }

    /// <summary>ラベルを置く矩形を物理ピクセルで返す。above なら、下に展開したサブリングを避けて上に置く。</summary>
    public static PixelRect LabelRect(Vec2 center, double scale, bool above = false) => new(
        (int)Math.Round(center.X - LabelWidth / 2 * scale),
        (int)Math.Round(center.Y +
            (above ? -(OuterEnd + LabelOffset + LabelHeight) : OuterEnd + LabelOffset) * scale),
        (int)Math.Round(LabelWidth * scale), (int)Math.Round(LabelHeight * scale));

    /// <summary>ホイールの回転方向へ比率を 1 段だけ進め、端で止める。</summary>
    public static WheelSplitRatio StepRatio(WheelSplitRatio ratio, int delta) =>
        (WheelSplitRatio)Math.Clamp((int)ratio + Math.Sign(delta),
            (int)WheelSplitRatio.OneThird, (int)WheelSplitRatio.TwoThirds);

    /// <summary>比率を切り替えられる操作かを返す。</summary>
    public static bool UsesRatio(WheelAction action) =>
        action is WheelAction.LeftHalf or WheelAction.RightHalf or WheelAction.TopHalf or WheelAction.BottomHalf;

    /// <summary>半分・3 分割・2/3 の、作業領域に対する割合を返す。該当しない操作は null。</summary>
    public static (double X0, double X1, double Y0, double Y1)? Fractions(WheelAction action, WheelSplitRatio ratio)
    {
        var share = ratio switch
        {
            WheelSplitRatio.OneThird => 1d / 3,
            WheelSplitRatio.TwoThirds => 2d / 3,
            _ => 0.5,
        };
        return action switch
        {
            WheelAction.LeftHalf => (0, share, 0, 1),
            WheelAction.RightHalf => (1 - share, 1, 0, 1),
            WheelAction.TopHalf => (0, 1, 0, share),
            WheelAction.BottomHalf => (0, 1, 1 - share, 1),
            WheelAction.LeftThird => (0, 1d / 3, 0, 1),
            WheelAction.CenterThird => (1d / 3, 2d / 3, 0, 1),
            WheelAction.RightThird => (2d / 3, 1, 0, 1),
            WheelAction.LeftTwoThirds => (0, 2d / 3, 0, 1),
            WheelAction.RightTwoThirds => (1d / 3, 1, 0, 1),
            _ => null,
        };
    }

    private static double Clamp(double value, int origin, int length, double extent) => length >= 2 * extent
        ? Math.Clamp(value, origin + extent, origin + length - extent)
        : origin + length / 2.0;

    private static int SectorIndex(double degrees)
    {
        var fromTop = (degrees + 90 + SectorDegrees / 2 + AngleEpsilon) % 360;
        return (int)((fromTop < 0 ? fromTop + 360 : fromTop) / SectorDegrees) % 8;
    }

    // ±180 度をまたいでも最短の差になるようにする。
    private static double Difference(double degrees, double from) => Math.IEEERemainder(degrees - from, 360);

    // 3 分割は、画面上で左から右 (縦に並ぶときは上から下) へ 左・中央・右 の順にする。
    // サブリングは角度の増える順に並ぶので、下側と左の真横では逆順にする。
    private static WheelAction[] Children(WheelSubmenu submenu, double parentDegrees)
    {
        if (submenu != WheelSubmenu.Thirds)
        {
            return _layouts;
        }

        var (sin, cos) = Math.SinCos(parentDegrees * Math.PI / 180);
        var reversed = sin > AngleEpsilon || (Math.Abs(sin) <= AngleEpsilon && cos < 0);
        return reversed
            ? [WheelAction.RightThird, WheelAction.CenterThird, WheelAction.LeftThird]
            : [WheelAction.LeftThird, WheelAction.CenterThird, WheelAction.RightThird];
    }
}
