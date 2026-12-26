using System.Runtime.Versioning;
using Snapwell.Core.Geometry;
using Snapwell.Core.Overlay;
using Snapwell.Core.Wheel;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct2D;
using Windows.Win32.Graphics.Direct2D.Common;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.DirectComposition;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.System.Com;

namespace Snapwell.App.Overlay;

/// <summary>アイコンの部品。中心を原点にした論理 DIP で、塗りの矩形か線分。</summary>
internal readonly record struct WheelStroke(double X1, double Y1, double X2, double Y2, bool Filled = false);

/// <summary>扇形が属する輪。</summary>
internal enum WheelRing { Inner, Outer, Sub }

/// <summary>描く扇形 1 つ分。長さは物理ピクセル、角度は画面座標の度。</summary>
internal readonly record struct WheelPiece(WheelAction Action, double InnerRadius, double OuterRadius,
    double StartDegrees, double SweepDegrees, double Opacity, bool Hovered, WheelRing Ring)
{
    /// <summary>操作を割り当てていない区画か。</summary>
    internal bool Blank => Action == WheelAction.None;
}

/// <summary>中心のキャンセル領域の見た目。長さは物理ピクセル。</summary>
internal readonly record struct WheelHub(double Radius, double CrossArm, double CrossWidth, OverlayColor Fill,
    OverlayColor Border, OverlayColor Cross, bool Dashed);

/// <summary>DirectComposition と代替の描画で共通の、形・配色・ラベル。座標はウィンドウの左上が原点。</summary>
internal static class WheelArt
{
    internal const double IconStrokeWidth = 1.6;
    // 出現を始めるときの大きさの割合。
    private const double AppearScale = 0.88;
    // 独立した花弁に見せる、隣り合う扇形の間の角度。
    private const double SectorGapDegrees = 3.4;
    // ホバー中の扇形を外へ出す距離 (DIP)。当たり判定は動かさない (縁で出入りを繰り返さないため)。
    private const double PopDistance = 3.5;
    private const double HubDrawRadius = 29;
    private const double DashLength = 3;
    private const double DashGap = 2.5;
    // 下に展開したサブリングがラベルに重なるとみなす、親の角度の正弦。
    private const double LabelAboveSine = 0.5;
    // 配色に無い、Ink の面に載せる文字の色と、比率の選択中だけに使う Snapwell Blue。
    private static readonly OverlayColor _inkTextLight = new(255, 255, 255, 255);
    private static readonly OverlayColor _inkTextDark = new(20, 20, 20, 255);
    private static readonly OverlayColor _snapwellBlue = new(31, 108, 159, 255);

    /// <summary>ホイールとラベルが収まるウィンドウの矩形を、画面の物理ピクセルで返す。</summary>
    internal static PixelRect Bounds(WheelScene scene)
    {
        var half = (int)Math.Ceiling(WheelLayout.Extent * scene.Scale);
        return new((int)Math.Round(scene.Center.X) - half, (int)Math.Round(scene.Center.Y) - half,
            2 * half, 2 * half);
    }

    /// <summary>出現・サブメニュー展開・せり出しの進捗を反映した扇形を返す。</summary>
    internal static IReadOnlyList<WheelPiece> Pieces(WheelScene scene)
    {
        var appear = Math.Clamp(scene.AppearProgress, 0, 1);
        var expand = Math.Clamp(scene.SubmenuProgress, 0, 1);
        var unit = scene.Scale * (AppearScale + (1 - AppearScale) * appear);
        WheelAction? parent = scene.Submenu switch
        {
            WheelSubmenu.Thirds => WheelAction.Thirds,
            WheelSubmenu.DisplayLayouts => WheelAction.DisplayLayouts,
            _ => null,
        };
        return WheelLayout.Sectors(scene.Submenu, scene.InnerSlots, scene.OuterSlots).Select(sector =>
        {
            var ring = sector.InnerRadius >= WheelLayout.SubStart ? WheelRing.Sub
                : sector.InnerRadius >= WheelLayout.OuterStart ? WheelRing.Outer : WheelRing.Inner;
            var pointed = sector.Action != WheelAction.None && sector.Action == scene.Hover;
            // サブリングを開いている親は、せり出したまま反転しておく。
            var open = ring == WheelRing.Outer && sector.Action == parent;
            var pop = PopDistance * (pointed ? scene.HoverPopProgress : open ? 1 : 0);
            double Place(double radius) => (ring == WheelRing.Sub
                ? WheelLayout.OuterEnd + (radius - WheelLayout.OuterEnd) * expand : radius) + pop;
            return new WheelPiece(sector.Action, Place(sector.InnerRadius) * unit, Place(sector.OuterRadius) * unit,
                sector.StartDegrees + SectorGapDegrees / 2, sector.SweepDegrees - SectorGapDegrees,
                ring == WheelRing.Sub ? appear * expand : appear, pointed || open, ring);
        }).ToArray();
    }

    /// <summary>扇形の中央の点を返す。</summary>
    internal static Vec2 IconCenter(WheelPiece piece, double center)
    {
        var angle = (piece.StartDegrees + piece.SweepDegrees / 2) * Math.PI / 180;
        var radius = (piece.InnerRadius + piece.OuterRadius) / 2;
        return new(center + radius * Math.Cos(angle), center + radius * Math.Sin(angle));
    }

    /// <summary>扇形の縁を線分にする。空きスロットは破線。</summary>
    internal static IEnumerable<(Vec2 From, Vec2 To)> Outline(WheelPiece piece, double center, double scale)
    {
        var from = piece.StartDegrees * Math.PI / 180;
        var sweep = piece.SweepDegrees * Math.PI / 180;
        var outer = piece.OuterRadius * sweep;
        var inner = piece.InnerRadius * sweep;
        var side = piece.OuterRadius - piece.InnerRadius;
        Vec2 Polar(double radius, double angle) =>
            new(center + radius * Math.Cos(angle), center + radius * Math.Sin(angle));
        // 外の弧、終わりの辺、内の弧 (逆向き)、始まりの辺の順にたどる。
        Vec2 At(double length)
        {
            if (length <= outer)
            {
                return Polar(piece.OuterRadius, from + length / piece.OuterRadius);
            }

            if (length <= outer + side)
            {
                return Polar(piece.OuterRadius - (length - outer), from + sweep);
            }

            return length <= outer + side + inner
                ? Polar(piece.InnerRadius, from + sweep - (length - outer - side) / piece.InnerRadius)
                : Polar(piece.InnerRadius + (length - outer - side - inner), from);
        }

        return Stroke(At, outer + side + inner + side, piece.Blank, scale);
    }

    /// <summary>中心の輪を線分にする。</summary>
    internal static IEnumerable<(Vec2 From, Vec2 To)> HubOutline(WheelHub hub, double center, double scale) =>
        Stroke(length => new(center + hub.Radius * Math.Cos(length / hub.Radius),
            center + hub.Radius * Math.Sin(length / hub.Radius)), 2 * Math.PI * hub.Radius, hub.Dashed, scale);

    // 長さに沿った点の関数を、実線か破線の線分に分ける。
    private static IEnumerable<(Vec2 From, Vec2 To)> Stroke(Func<double, Vec2> at, double length, bool dashed,
        double scale)
    {
        var dash = (dashed ? DashLength : 4) * scale;
        var step = dash + (dashed ? DashGap * scale : 0);
        for (var start = 0.0; start < length; start += step)
        {
            var end = Math.Min(start + dash, length);
            var middle = (start + end) / 2;
            yield return (at(start), at(middle));
            yield return (at(middle), at(end));
        }
    }

    /// <summary>中心のキャンセル領域の配色と寸法を返す。</summary>
    internal static WheelHub Hub(WheelScene scene)
    {
        var palette = OverlayPalette.For(scene.Theme);
        var appear = Math.Clamp(scene.AppearProgress, 0, 1);
        var hovered = scene.HubHovered;
        var unit = scene.Scale * (AppearScale + (1 - AppearScale) * appear);
        return new(HubDrawRadius * unit, 5 * unit, 1.45 * unit,
            Fade(palette.Surface, appear * (hovered ? 0.88 : 0.42)),
            Fade(hovered ? palette.Ink : palette.BorderStrong, appear),
            Fade(hovered ? palette.Ink : palette.Muted, appear), !hovered);
    }

    /// <summary>操作を表すアイコンを返す。</summary>
    internal static IReadOnlyList<WheelStroke> Icon(WheelAction action) => action switch
    {
        WheelAction.TopHalf => [.. Frame(), new(-9, -7, 9, 0, true)],
        WheelAction.BottomHalf => [.. Frame(), new(-9, 0, 9, 7, true)],
        WheelAction.LeftHalf => [.. Frame(), new(-9, -7, 0, 7, true)],
        WheelAction.RightHalf => [.. Frame(), new(0, -7, 9, 7, true)],
        WheelAction.TopLeftQuarter => [.. Frame(), new(-9, -7, 0, 0, true)],
        WheelAction.TopRightQuarter => [.. Frame(), new(0, -7, 9, 0, true)],
        WheelAction.BottomLeftQuarter => [.. Frame(), new(-9, 0, 0, 7, true)],
        WheelAction.BottomRightQuarter => [.. Frame(), new(0, 0, 9, 7, true)],
        WheelAction.LeftThird => [.. Frame(), new(-9, -7, -3, 7, true)],
        WheelAction.CenterThird => [.. Frame(), new(-3, -7, 3, 7, true)],
        WheelAction.RightThird => [.. Frame(), new(3, -7, 9, 7, true)],
        WheelAction.Thirds => [.. Frame(), new(-3, -7, -3, 7), new(3, -7, 3, 7)],
        WheelAction.Fill => [.. Frame(), new(-6, -4, 6, 4, true)],
        WheelAction.Center => [.. Frame(), new(-3, -2.5, 3, 2.5, true)],
        WheelAction.GrowUniform => [new(-7, 0, 7, 0), new(0, -7, 0, 7)],
        WheelAction.ShrinkUniform => [new(-7, 0, 7, 0)],
        WheelAction.NextMonitor =>
            [new(-9, -5, -3, 5, true), new(0, 0, 9, 0), new(9, 0, 5, -4), new(9, 0, 5, 4)],
        WheelAction.Restore => [new(7, 6, 7, -2), new(7, -2, -7, -2), new(-7, -2, -3, -6), new(-7, -2, -3, 2)],
        WheelAction.DisplayLayouts => [.. Frame(), new(0, -7, 0, 7), new(0, 0, 9, 0)],
        WheelAction.ArrangeColumns => [new(-9, -7, -4, 7, true), new(-2.5, -7, 2.5, 7, true), new(4, -7, 9, 7, true)],
        WheelAction.ArrangeRows => [new(-9, -7, 9, -3, true), new(-9, -2, 9, 2, true), new(-9, 3, 9, 7, true)],
        WheelAction.ArrangeGrid => [new(-9, -7, -1, -1, true), new(1, -7, 9, -1, true), new(-9, 1, -1, 7, true),
            new(1, 1, 9, 7, true)],
        WheelAction.ArrangeMainAndStack =>
            [new(-9, -7, 1, 7, true), new(3, -7, 9, -1, true), new(3, 1, 9, 7, true)],
        WheelAction.SnapAdjacentLeft =>
            [new(-9, -7, -9, 7), new(9, 0, -5, 0), new(-5, 0, -1, -4), new(-5, 0, -1, 4)],
        WheelAction.SnapAdjacentRight =>
            [new(9, -7, 9, 7), new(-9, 0, 5, 0), new(5, 0, 1, -4), new(5, 0, 1, 4)],
        WheelAction.SnapAdjacentUp =>
            [new(-7, -9, 7, -9), new(0, 9, 0, -5), new(0, -5, -4, -1), new(0, -5, 4, -1)],
        WheelAction.SnapAdjacentDown =>
            [new(-7, 9, 7, 9), new(0, -9, 0, 5), new(0, 5, -4, 1), new(0, 5, 4, 1)],
        WheelAction.PreviousMonitor =>
            [new(3, -5, 9, 5, true), new(0, 0, -9, 0), new(-9, 0, -5, -4), new(-9, 0, -5, 4)],
        WheelAction.ArrangeAllMonitors =>
            [.. Box(-10, -6, -1, 6), .. Box(1, -6, 10, 6), new(-10, 0, -1, 0), new(1, 0, 10, 0)],
        WheelAction.CenterKeepSize => [.. Frame(), .. Box(-3.5, -2.5, 3.5, 2.5)],
        WheelAction.OpenLauncher => [.. Frame(), new(-9, -3, 9, -3), new(-3, -3, -3, 7)],
        WheelAction.LeftTwoThirds => [.. Frame(), new(-9, -7, 3, 7, true)],
        WheelAction.RightTwoThirds => [.. Frame(), new(-3, -7, 9, 7, true)],
        WheelAction.ToggleTopMost =>
            [new(-3.5, -7, 3.5, -7), new(3.5, -7, 2.2, -1.5), new(2.2, -1.5, 4.5, 1), new(4.5, 1, -4.5, 1),
                new(-4.5, 1, -2.2, -1.5), new(-2.2, -1.5, -3.5, -7), new(0, 1, 0, 8)],
        WheelAction.Minimize => [new(-6, 5, 6, 5)],
        WheelAction.CloseWindow => [new(-5, -5, 5, 5), new(5, -5, -5, 5)],
        _ => [],
    };

    private static WheelStroke[] Frame() => Box(-9, -7, 9, 7);

    private static WheelStroke[] Box(double left, double top, double right, double bottom) =>
        [new(left, top, right, top), new(right, top, right, bottom), new(right, bottom, left, bottom),
            new(left, bottom, left, top)];

    /// <summary>扇形の塗り。ホバー中は Ink に反転し、空きスロットは淡く透かす。</summary>
    internal static OverlayColor Fill(OverlayPalette palette, WheelPiece piece) => Fade(
        piece.Hovered ? palette.Ink
            : piece.Blank ? Fade(palette.Surface2, 0.45)
            : piece.Ring == WheelRing.Outer ? palette.Surface2 : palette.Surface,
        piece.Opacity);

    /// <summary>扇形の縁の色。</summary>
    internal static OverlayColor Border(OverlayPalette palette, WheelPiece piece) => Fade(
        piece.Hovered ? palette.Ink : piece.Blank ? palette.Border : palette.BorderStrong, piece.Opacity);

    /// <summary>アイコンの色。外リングは一段控えめにする。</summary>
    internal static OverlayColor IconColor(OverlayTheme theme, WheelPiece piece)
    {
        var palette = OverlayPalette.For(theme);
        return Fade(piece.Hovered ? InkText(theme)
            : piece.Ring == WheelRing.Outer ? palette.Muted : palette.Ink, piece.Opacity);
    }

    private static OverlayColor InkText(OverlayTheme theme) =>
        theme == OverlayTheme.Dark ? _inkTextDark : _inkTextLight;

    internal static OverlayColor Fade(OverlayColor color, double opacity) =>
        new(color.Red, color.Green, color.Blue, (byte)Math.Round(color.Alpha * Math.Clamp(opacity, 0, 1)));

    /// <summary>下部のラベル (操作名・キー・比率) を画素にする。表示するものがなければ null。</summary>
    internal static LauncherPanelLayer? Label(WheelScene scene)
    {
        if (scene.Label.Length == 0)
        {
            return null;
        }

        var scale = scene.Scale;
        int Px(double value) => (int)Math.Round(value * scale);
        using var text = new GdiOverlayText(scale);
        const double Padding = 12;
        const double Spacing = 10;
        const double Badge = 32;
        var name = text.Measure(scene.Label, 13, false, true) + 2;
        var shortcut = scene.Shortcut.Length == 0 ? 0 : text.Measure(scene.Shortcut, 12, true) + 2;
        var content = name + (shortcut > 0 ? Spacing + shortcut : 0) + (scene.ShowRatio ? Spacing + 3 * Badge : 0);
        var width = Px(Math.Min(WheelLayout.LabelWidth, content + 2 * Padding));
        var height = Px(WheelLayout.LabelHeight);
        var palette = OverlayPalette.For(scene.Theme);
        // 中心と空きスロットは何も実行しないので、反転しない控えめな面にする。
        var idle = scene.Hover == WheelAction.None;
        var inverted = InkText(scene.Theme);
        var dark = scene.Theme == OverlayTheme.Dark;
        var frame = OverlayPainter.Create(width, height);
        FillRounded(frame, 0, 0, width, height, height / 2.0, idle ? palette.BorderStrong : palette.Ink);
        FillRounded(frame, 1, 1, width - 2, height - 2, (height - 2) / 2.0, idle ? palette.Surface : palette.Ink);
        var area = new PixelRect(0, 0, width, height);
        var x = Padding;
        void Write(string value, double length, double size, bool mono, bool bold, OverlayColor color)
        {
            var left = Math.Min(Px(x), width);
            text.Draw(frame, area, new(value, new(left, 0, Math.Min(Px(length), width - left), height), size,
                Mono: mono, Center: true, Bold: bold), color, centerFontBody: true);
        }

        Write(scene.Label, name, 13, false, true, idle ? palette.Muted : inverted);
        x += name;
        if (shortcut > 0)
        {
            x += Spacing;
            FillRounded(frame, Px(x - 3), Px(6), Px(shortcut + 6), height - 2 * Px(6), Px(5),
                Fade(inverted, dark ? 0.14 : 0.18));
            Write(scene.Shortcut, shortcut, 12, true, false, idle ? palette.Muted : inverted);
            x += shortcut;
        }

        if (scene.ShowRatio)
        {
            x += Spacing;
            foreach (var (ratio, value) in new[] { (WheelSplitRatio.OneThird, "1/3"),
                (WheelSplitRatio.OneHalf, "1/2"), (WheelSplitRatio.TwoThirds, "2/3") })
            {
                var active = ratio == scene.Ratio;
                if (active)
                {
                    FillRounded(frame, Px(x), Px(5), Px(Badge - 2), height - 2 * Px(5), Px(6), _snapwellBlue);
                }

                Write(value, Badge - 2, 12, true, active,
                    active ? _inkTextLight : Fade(inverted, dark ? 0.55 : 0.62));
                x += Badge;
            }
        }

        var center = (int)Math.Ceiling(WheelLayout.Extent * scale);
        var above = WheelLayout.SubmenuDegrees(scene.Submenu, scene.OuterSlots) is { } parent &&
            Math.Sin(parent * Math.PI / 180) > LabelAboveSine;
        var top = WheelLayout.LabelRect(new(center, center), scale, above).Y;
        return new(new(center - width / 2, top, width, height), frame);
    }

    /// <summary>代替の描画経路で使う、ホイール全体の画素。</summary>
    internal static OverlayFrame Rasterize(WheelScene scene)
    {
        var bounds = Bounds(scene);
        var center = bounds.Width / 2.0;
        var frame = OverlayPainter.Create(bounds.Width, bounds.Height);
        var palette = OverlayPalette.For(scene.Theme);
        var pieces = Pieces(scene);
        foreach (var piece in pieces)
        {
            FillSector(frame, center, piece, Fill(palette, piece));
            foreach (var (from, to) in Outline(piece, center, scene.Scale))
            {
                DrawSegment(frame, from, to, scene.Scale, Border(palette, piece));
            }
        }

        foreach (var piece in pieces)
        {
            var color = IconColor(scene.Theme, piece);
            var at = IconCenter(piece, center);
            foreach (var stroke in Icon(piece.Action))
            {
                var (x1, y1) = (at.X + stroke.X1 * scene.Scale, at.Y + stroke.Y1 * scene.Scale);
                var (x2, y2) = (at.X + stroke.X2 * scene.Scale, at.Y + stroke.Y2 * scene.Scale);
                if (stroke.Filled)
                {
                    FillRounded(frame, x1, y1, x2 - x1, y2 - y1, 0, color);
                }
                else
                {
                    DrawSegment(frame, new(x1, y1), new(x2, y2), IconStrokeWidth * scene.Scale, color);
                }
            }
        }

        var hub = Hub(scene);
        FillRounded(frame, center - hub.Radius, center - hub.Radius, 2 * hub.Radius, 2 * hub.Radius, hub.Radius,
            hub.Fill);
        foreach (var (from, to) in HubOutline(hub, center, scene.Scale))
        {
            DrawSegment(frame, from, to, scene.Scale, hub.Border);
        }

        var arm = hub.CrossArm;
        DrawSegment(frame, new(center - arm, center - arm), new(center + arm, center + arm), hub.CrossWidth,
            hub.Cross);
        DrawSegment(frame, new(center + arm, center - arm), new(center - arm, center + arm), hub.CrossWidth,
            hub.Cross);

        MakeHittable(frame, center, scene);
        if (Label(scene) is { } label)
        {
            OverlayPainter.Composite(frame, label.Frame, label.Bounds.X, label.Bounds.Y);
        }

        return frame;
    }

    // レイヤードウィンドウはアルファ 0 の画素のクリックを背後へ通す (実機未確認)。
    // 当たり判定で内側になる画素は、中央・扇形の隙間・サブリングとの間も最低 1 にする。
    private static void MakeHittable(OverlayFrame frame, double center, WheelScene scene)
    {
        var middle = new Vec2(center, center);
        for (var y = 0; y < frame.Height; y++)
        {
            for (var x = 0; x < frame.Width; x++)
            {
                var alpha = (y * frame.Width + x) * 4 + 3;
                if (frame.Pixels[alpha] == 0 &&
                    !WheelLayout.HitTest(new(x + 0.5, y + 0.5), middle, scene.Scale, scene.Submenu,
                        scene.InnerSlots, scene.OuterSlots).IsOutside)
                {
                    frame.Pixels[alpha] = 1;
                }
            }
        }
    }

    // 画素ごとに 4 点を調べて、扇形の縁を滑らかにする。
    private static void FillSector(OverlayFrame frame, double center, WheelPiece piece, OverlayColor color)
    {
        var reach = (int)Math.Ceiling(piece.OuterRadius);
        var from = Math.Max(0, (int)center - reach);
        var to = Math.Min(frame.Width, (int)center + reach + 1);
        var middle = piece.StartDegrees + piece.SweepDegrees / 2;
        for (var y = from; y < to; y++)
        {
            for (var x = from; x < to; x++)
            {
                var samples = 0;
                for (var sample = 0; sample < 4; sample++)
                {
                    var dx = x + 0.25 + 0.5 * (sample % 2) - center;
                    var dy = y + 0.25 + 0.5 * (sample / 2) - center;
                    var squared = dx * dx + dy * dy;
                    if (squared >= piece.InnerRadius * piece.InnerRadius &&
                        squared <= piece.OuterRadius * piece.OuterRadius &&
                        Math.Abs(Math.IEEERemainder(Math.Atan2(dy, dx) * 180 / Math.PI - middle, 360))
                            <= piece.SweepDegrees / 2)
                    {
                        samples++;
                    }
                }

                Blend(frame, x, y, color, samples / 4.0);
            }
        }
    }

    private static void FillRounded(OverlayFrame frame, double left, double top, double width, double height,
        double radius, OverlayColor color)
    {
        var (halfWidth, halfHeight) = (width / 2, height / 2);
        for (var y = Math.Max(0, (int)top); y < Math.Min(frame.Height, (int)Math.Ceiling(top + height)); y++)
        {
            for (var x = Math.Max(0, (int)left); x < Math.Min(frame.Width, (int)Math.Ceiling(left + width)); x++)
            {
                var dx = Math.Abs(x + 0.5 - left - halfWidth) - (halfWidth - radius);
                var dy = Math.Abs(y + 0.5 - top - halfHeight) - (halfHeight - radius);
                var outside = Math.Sqrt(Math.Pow(Math.Max(dx, 0), 2) + Math.Pow(Math.Max(dy, 0), 2));
                var distance = outside + Math.Min(Math.Max(dx, dy), 0) - radius;
                Blend(frame, x, y, color, 0.5 - distance);
            }
        }
    }

    private static void DrawSegment(OverlayFrame frame, Vec2 from, Vec2 to, double width, OverlayColor color)
    {
        var direction = to - from;
        var squared = direction.X * direction.X + direction.Y * direction.Y;
        for (var y = Math.Max(0, (int)(Math.Min(from.Y, to.Y) - width));
            y < Math.Min(frame.Height, (int)(Math.Max(from.Y, to.Y) + width) + 1); y++)
        {
            for (var x = Math.Max(0, (int)(Math.Min(from.X, to.X) - width));
                x < Math.Min(frame.Width, (int)(Math.Max(from.X, to.X) + width) + 1); x++)
            {
                var point = new Vec2(x + 0.5, y + 0.5) - from;
                var along = squared > 0
                    ? Math.Clamp((point.X * direction.X + point.Y * direction.Y) / squared, 0, 1) : 0;
                Blend(frame, x, y, color, width / 2 + 0.5 - (point - direction * along).Length);
            }
        }
    }

    // 乗算済み BGRA へ重ねる。
    private static void Blend(OverlayFrame frame, int x, int y, OverlayColor color, double coverage)
    {
        var alpha = color.Alpha / 255.0 * Math.Clamp(coverage, 0, 1);
        if (alpha <= 0)
        {
            return;
        }

        var index = (y * frame.Width + x) * 4;
        var pixels = frame.Pixels;
        pixels[index] = (byte)Math.Round(color.Blue * alpha + pixels[index] * (1 - alpha));
        pixels[index + 1] = (byte)Math.Round(color.Green * alpha + pixels[index + 1] * (1 - alpha));
        pixels[index + 2] = (byte)Math.Round(color.Red * alpha + pixels[index + 2] * (1 - alpha));
        pixels[index + 3] = (byte)Math.Round(255 * alpha + pixels[index + 3] * (1 - alpha));
    }
}

/// <summary>ホイールを描く D3D11・Direct2D・DirectComposition のデバイスとスワップチェーン。作ったスレッドだけで使う。</summary>
[SupportedOSPlatform("windows10.0.22000")]
internal sealed unsafe class DCompWheelGraphics(HWND window) : IDisposable
{
    // 一度にまとめて描く図形が多いと、ドライバーがメモリーを確保して手放さないため、区切って流す。
    private const int PiecesPerPass = 8;

    private ID3D11Device* _device;
    private ID3D11DeviceContext* _immediate;
    private IDXGIDevice* _dxgiDevice;
    private IDXGIFactory2* _dxgiFactory;
    private ID2D1Factory1* _factory;
    private ID2D1Device* _d2dDevice;
    private ID2D1DeviceContext* _context;
    private ID2D1SolidColorBrush* _brush;
    private IDCompositionDevice* _composition;
    private IDCompositionTarget* _target;
    private IDCompositionVisual* _visual;
    private IDXGISwapChain1* _swapChain;
    private ID2D1Bitmap1* _backBuffer;
    private ID2D1Bitmap1* _label;
    private int _size;
    private bool _committed;

    /// <summary>1 回分を描いて画面へ出す。</summary>
    internal void Draw(WheelScene scene)
    {
        if (_visual is null)
        {
            CreateDevices();
        }

        var size = WheelArt.Bounds(scene).Width;
        if (_size != size)
        {
            CreateSurface(size);
        }

        var label = WheelArt.Label(scene);
        UploadLabel(label);
        DrawFrame(scene, label);
        _swapChain->Present(0, 0).ThrowOnFailure();
        if (!_committed)
        {
            _visual->SetContent((IUnknown*)_swapChain);
            _composition->Commit();
            _committed = true;
        }
    }

    /// <summary>デバイス一式を手放す。デバイスを失った後や、作成の途中で失敗した後にも呼べる。</summary>
    internal void ReleaseDevices()
    {
        if (_context is not null)
        {
            _context->SetTarget(null);
        }

        DCompComPointer.Release(ref _visual);
        DCompComPointer.Release(ref _target);
        DCompComPointer.Release(ref _composition);
        ReleaseSurface();
        DCompComPointer.Release(ref _label);
        DCompComPointer.Release(ref _brush);
        DCompComPointer.Release(ref _context);
        DCompComPointer.Release(ref _d2dDevice);
        DCompComPointer.Release(ref _factory);
        if (_immediate is not null)
        {
            _immediate->ClearState();
            _immediate->Flush();
        }

        DCompComPointer.Release(ref _immediate);
        DCompComPointer.Release(ref _dxgiFactory);
        DCompComPointer.Release(ref _dxgiDevice);
        DCompComPointer.Release(ref _device);
    }

    public void Dispose() => ReleaseDevices();

    private void ReleaseSurface()
    {
        DCompComPointer.Release(ref _backBuffer);
        DCompComPointer.Release(ref _swapChain);
        _size = 0;
        _committed = false;
    }

    private void CreateDevices()
    {
        if (CreateD3D(D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE).Failed)
        {
            CreateD3D(D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP).ThrowOnFailure();
        }

        _device->QueryInterface(out _dxgiDevice).ThrowOnFailure();
        IDXGIAdapter* adapter = null;
        try
        {
            _dxgiDevice->GetAdapter(&adapter);
            adapter->GetParent(out _dxgiFactory);
        }
        finally
        {
            DCompComPointer.Release(ref adapter);
        }

        PInvoke.D2D1CreateFactory(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_SINGLE_THREADED, ID2D1Factory1.IID_Guid,
            null, out var factory).ThrowOnFailure();
        _factory = (ID2D1Factory1*)factory;
        fixed (ID2D1Device** device = &_d2dDevice)
        {
            _factory->CreateDevice(_dxgiDevice, device);
        }

        fixed (ID2D1DeviceContext** context = &_context)
        {
            _d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS.D2D1_DEVICE_CONTEXT_OPTIONS_NONE, context);
        }

        // 座標は物理ピクセルで渡す。D2D の DIP 換算を挟まない。
        _context->SetUnitMode(D2D1_UNIT_MODE.D2D1_UNIT_MODE_PIXELS);
        var transparent = default(D2D1_COLOR_F);
        fixed (ID2D1SolidColorBrush** brush = &_brush)
        {
            _context->CreateSolidColorBrush(&transparent, null, brush);
        }

        PInvoke.DCompositionCreateDevice(_dxgiDevice, out _composition).ThrowOnFailure();
        fixed (IDCompositionTarget** target = &_target)
        fixed (IDCompositionVisual** visual = &_visual)
        {
            _composition->CreateTargetForHwnd(window, true, target);
            _composition->CreateVisual(visual);
        }

        _target->SetRoot(_visual);
    }

    private HRESULT CreateD3D(D3D_DRIVER_TYPE type)
    {
        fixed (ID3D11Device** device = &_device)
        fixed (ID3D11DeviceContext** immediate = &_immediate)
        {
            return PInvoke.D3D11CreateDevice(null, type, default,
                D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT, null, 0, PInvoke.D3D11_SDK_VERSION,
                device, null, immediate);
        }
    }

    private void CreateSurface(int size)
    {
        _context->SetTarget(null);
        ReleaseSurface();
        var description = new DXGI_SWAP_CHAIN_DESC1
        {
            Width = (uint)size,
            Height = (uint)size,
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new() { Count = 1 },
            BufferUsage = DXGI_USAGE.DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount = 2,
            Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH,
            SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
            AlphaMode = DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_PREMULTIPLIED,
        };
        fixed (IDXGISwapChain1** swapChain = &_swapChain)
        {
            _dxgiFactory->CreateSwapChainForComposition((IUnknown*)_device, &description, null, swapChain);
        }

        IDXGISurface* buffer = null;
        try
        {
            var iid = IDXGISurface.IID_Guid;
            _swapChain->GetBuffer(0, &iid, (void**)&buffer);
            var properties = BitmapProperties(D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_TARGET |
                D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_CANNOT_DRAW);
            fixed (ID2D1Bitmap1** bitmap = &_backBuffer)
            {
                _context->CreateBitmapFromDxgiSurface(buffer, &properties, bitmap);
            }
        }
        finally
        {
            DCompComPointer.Release(ref buffer);
        }

        _size = size;
    }

    private static D2D1_BITMAP_PROPERTIES1 BitmapProperties(D2D1_BITMAP_OPTIONS options) => new()
    {
        pixelFormat = new()
        {
            format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
        },
        dpiX = 96,
        dpiY = 96,
        bitmapOptions = options,
    };

    private void UploadLabel(LauncherPanelLayer? label)
    {
        DCompComPointer.Release(ref _label);
        if (label is null)
        {
            return;
        }

        var frame = label.Frame;
        var properties = BitmapProperties(D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_NONE);
        fixed (byte* pixels = frame.Pixels)
        fixed (ID2D1Bitmap1** bitmap = &_label)
        {
            _context->CreateBitmap(new() { width = (uint)frame.Width, height = (uint)frame.Height }, pixels,
                (uint)frame.Width * 4, &properties, bitmap);
        }
    }

    private void DrawFrame(WheelScene scene, LauncherPanelLayer? label)
    {
        var palette = OverlayPalette.For(scene.Theme);
        var center = _size / 2.0;
        var transparent = default(D2D1_COLOR_F);
        var pieces = WheelArt.Pieces(scene);
        HRESULT result;
        _context->BeginDraw();
        try
        {
            _context->SetTarget((ID2D1Image*)_backBuffer);
            _context->Clear(&transparent);
            for (var index = 0; index < pieces.Count; index++)
            {
                if (index > 0 && index % PiecesPerPass == 0)
                {
                    _context->Flush(null, null);
                    _immediate->Flush();
                }

                var piece = pieces[index];
                DrawSector(center, piece, WheelArt.Fill(palette, piece), WheelArt.Border(palette, piece),
                    scene.Scale);
                DrawIcon(center, piece, scene.Scale, WheelArt.IconColor(scene.Theme, piece));
            }

            DrawHub(center, WheelArt.Hub(scene), scene.Scale);

            if (label is not null)
            {
                var bounds = label.Bounds;
                var to = ToRect(bounds.X, bounds.Y, bounds.Right, bounds.Bottom);
                _context->DrawBitmap((ID2D1Bitmap*)_label, &to, (float)Math.Clamp(scene.AppearProgress, 0, 1),
                    D2D1_INTERPOLATION_MODE.D2D1_INTERPOLATION_MODE_NEAREST_NEIGHBOR, null, null);
            }
        }
        finally
        {
            result = _context->EndDraw(null, null);
        }

        result.ThrowOnFailure();
    }

    private void DrawSector(double center, WheelPiece piece, OverlayColor fill, OverlayColor border, double scale)
    {
        D2D_POINT_2F At(double radius, double degrees) => new()
        {
            x = (float)(center + radius * Math.Cos(degrees * Math.PI / 180)),
            y = (float)(center + radius * Math.Sin(degrees * Math.PI / 180)),
        };
        D2D1_ARC_SEGMENT Arc(double radius, double degrees, D2D1_SWEEP_DIRECTION direction) => new()
        {
            point = At(radius, degrees),
            size = new() { width = (float)radius, height = (float)radius },
            sweepDirection = direction,
            arcSize = D2D1_ARC_SIZE.D2D1_ARC_SIZE_SMALL,
        };
        var end = piece.StartDegrees + piece.SweepDegrees;
        var outer = Arc(piece.OuterRadius, end, D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_CLOCKWISE);
        var inner = Arc(piece.InnerRadius, piece.StartDegrees,
            D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_COUNTER_CLOCKWISE);
        ID2D1PathGeometry1* path = null;
        ID2D1GeometrySink* sink = null;
        try
        {
            _factory->CreatePathGeometry(&path);
            path->Open(&sink);
            sink->BeginFigure(At(piece.OuterRadius, piece.StartDegrees), D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_FILLED);
            sink->AddArc(&outer);
            sink->AddLine(At(piece.InnerRadius, end));
            sink->AddArc(&inner);
            sink->EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_CLOSED);
            sink->Close();
            SetColor(fill);
            _context->FillGeometry((ID2D1Geometry*)path, (ID2D1Brush*)_brush, null);
            SetColor(border);
            if (piece.Blank)
            {
                DrawSegments(WheelArt.Outline(piece, center, scale), scale);
            }
            else
            {
                _context->DrawGeometry((ID2D1Geometry*)path, (ID2D1Brush*)_brush, (float)scale, null);
            }
        }
        finally
        {
            DCompComPointer.Release(ref sink);
            DCompComPointer.Release(ref path);
        }
    }

    private void DrawHub(double center, WheelHub hub, double scale)
    {
        var ellipse = new D2D1_ELLIPSE
        {
            point = new() { x = (float)center, y = (float)center },
            radiusX = (float)hub.Radius,
            radiusY = (float)hub.Radius,
        };
        SetColor(hub.Fill);
        _context->FillEllipse(&ellipse, (ID2D1Brush*)_brush);
        SetColor(hub.Border);
        DrawSegments(WheelArt.HubOutline(hub, center, scale), scale);
        SetColor(hub.Cross);
        var arm = hub.CrossArm;
        DrawSegments([(new(center - arm, center - arm), new(center + arm, center + arm)),
            (new(center + arm, center - arm), new(center - arm, center + arm))], hub.CrossWidth);
    }

    // 今のブラシの色で線分を引く。
    private void DrawSegments(IEnumerable<(Vec2 From, Vec2 To)> segments, double width)
    {
        foreach (var (from, to) in segments)
        {
            _context->DrawLine(new() { x = (float)from.X, y = (float)from.Y },
                new() { x = (float)to.X, y = (float)to.Y }, (ID2D1Brush*)_brush, (float)width, null);
        }
    }

    private void DrawIcon(double center, WheelPiece piece, double scale, OverlayColor color)
    {
        var at = WheelArt.IconCenter(piece, center);
        SetColor(color);
        foreach (var stroke in WheelArt.Icon(piece.Action))
        {
            var (x1, y1) = ((float)(at.X + stroke.X1 * scale), (float)(at.Y + stroke.Y1 * scale));
            var (x2, y2) = ((float)(at.X + stroke.X2 * scale), (float)(at.Y + stroke.Y2 * scale));
            if (stroke.Filled)
            {
                var rect = ToRect(x1, y1, x2, y2);
                _context->FillRectangle(&rect, (ID2D1Brush*)_brush);
            }
            else
            {
                _context->DrawLine(new() { x = x1, y = y1 }, new() { x = x2, y = y2 }, (ID2D1Brush*)_brush,
                    (float)(WheelArt.IconStrokeWidth * scale), null);
            }
        }
    }

    private void SetColor(OverlayColor color)
    {
        var value = new D2D1_COLOR_F
        {
            r = color.Red / 255f,
            g = color.Green / 255f,
            b = color.Blue / 255f,
            a = color.Alpha / 255f,
        };
        _brush->SetColor(&value);
    }

    private static D2D_RECT_F ToRect(double left, double top, double right, double bottom) =>
        new() { left = (float)left, top = (float)top, right = (float)right, bottom = (float)bottom };
}
