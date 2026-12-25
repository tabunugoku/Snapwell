using Snapwell.Core.Geometry;

namespace Snapwell.Core.Overlay;

/// <summary>物理ピクセルの実数による矩形。サーフェスの左上を原点とする。</summary>
public readonly record struct SceneRect(double X, double Y, double Width, double Height);

/// <summary>区画の下に敷く、ぼかした影。</summary>
public sealed record ZonePreviewShadow(OverlayColor Color, double BlurDeviation, double OffsetY);

/// <summary>
/// 枠の一辺と、その終わりから時計回りに続く角。座標は線の中心を通る。
/// 周上の位置は、破線の位相を枠全体でつなぐための、左上の角の終わりからの長さ。
/// </summary>
public readonly record struct ZonePreviewBorderSide(Vec2 Start, Vec2 End, Vec2 CornerEnd, double Position,
    double CornerPosition);

/// <summary>描く区画。枠を描かないときは <see cref="BorderColor"/> が null になる。</summary>
public sealed record ZonePreviewZone(SceneRect Bounds, double CornerRadius, double BorderThickness,
    OverlayColor FillColor, OverlayColor? BorderColor, ZonePreviewShadow Shadow)
{
    /// <summary>線の中心を通る角の半径。</summary>
    public double BorderRadius => CornerRadius - BorderThickness / 2;

    /// <summary>隣の区画へ重ならないよう区画の内側に収めた枠を、上辺から時計回りの四辺に分ける。</summary>
    public ZonePreviewBorderSide[] GetBorderSides()
    {
        var inset = BorderThickness / 2;
        var (left, top) = (Bounds.X + inset, Bounds.Y + inset);
        var (right, bottom) = (Bounds.X + Bounds.Width - inset, Bounds.Y + Bounds.Height - inset);
        var radius = BorderRadius;
        // 周上の長さは、画素で描く経路と同じく区画の外周で測る。
        var horizontal = Bounds.Width - 2 * CornerRadius;
        var vertical = Bounds.Height - 2 * CornerRadius;
        var arc = Math.PI * CornerRadius / 2;
        return
        [
            new(new(left + radius, top), new(right - radius, top), new(right, top + radius), 0, horizontal),
            new(new(right, top + radius), new(right, bottom - radius), new(right - radius, bottom),
                horizontal + arc, horizontal + arc + vertical),
            new(new(right - radius, bottom), new(left + radius, bottom), new(left, bottom - radius),
                horizontal + vertical + 2 * arc, 2 * horizontal + vertical + 2 * arc),
            new(new(left, bottom - radius), new(left, top + radius), new(left + radius, top),
                2 * horizontal + vertical + 3 * arc, 2 * horizontal + 2 * vertical + 3 * arc),
        ];
    }
}

/// <summary>起点から予測点までの破線と、予測点の円。</summary>
public sealed record ZonePreviewPrediction(Vec2 Start, Vec2 End, Vec2 PointCenter, double PointRadius,
    OverlayColor LineColor, OverlayColor PointColor)
{
    /// <summary>向きを決められない短さなら、線を描かず点だけを描く。</summary>
    public bool HasLine => (End - Start).Length >= 0.001;
}

/// <summary>
/// 区画プレビュー 1 回分の描画内容。寸法と配色は <see cref="OverlayPainter.Preview"/> にそろえ、
/// GPU で描くための座標はサーフェスの左上を原点とする物理ピクセルで持つ。
/// </summary>
public sealed record ZonePreviewScene
{
    private const double ShadowDeviation = 5;
    private const double ShadowOffset = 2;
    private static readonly OverlayColor _shadowColor = new(0, 0, 0, 89);

    private ZonePreviewScene(PixelRect workArea, PixelRect target, OverlayTheme theme, double scale,
        bool showZoneLines, bool showPredictionLine, Vec2? origin, Vec2? prediction)
    {
        WorkArea = workArea;
        Target = target;
        Theme = theme;
        Scale = scale;
        ShowZoneLines = showZoneLines;
        ShowPredictionLine = showPredictionLine;
        Origin = origin;
        PredictionPoint = prediction;
        LineThickness = Math.Max(1, Math.Round(2 * scale, MidpointRounding.AwayFromZero));
        DashLength = 6 * scale;

        // 塗りも枠も見えない区画の影だけが、隣のモニターからはみ出して見えないようにする。
        var hasZone = target.Intersects(workArea);
        Vec2? end = showPredictionLine && origin is { } start && IsFinite(start) &&
            IsFinite(prediction ?? target.Center) ? prediction ?? target.Center : null;
        var pointRadius = Math.Max(1, Math.Round(4 * scale));
        // 影の絵を画素の境界にそろえて貼れるよう、ずらす量は整数にする。
        var shadowOffset = Math.Round(ShadowOffset * scale, MidpointRounding.AwayFromZero);

        PixelRect? bounds = null;
        if (hasZone)
        {
            // ガウスぼかしは標準偏差の 3 倍まで広がる。
            var padding = 3 * ShadowDeviation * scale;
            bounds = Union(bounds, Clip(workArea, target.X - padding, target.Y - padding, target.Right + padding,
                target.Bottom + padding + shadowOffset));
        }

        if (end is { } stop)
        {
            var from = origin!.Value;
            var half = LineThickness / 2;
            bounds = Union(bounds, Clip(workArea, Math.Min(from.X, stop.X) - half, Math.Min(from.Y, stop.Y) - half,
                Math.Max(from.X, stop.X) + half, Math.Max(from.Y, stop.Y) + half));
            var center = new Vec2(Math.Floor(stop.X), Math.Floor(stop.Y));
            bounds = Union(bounds, Clip(workArea, center.X - pointRadius, center.Y - pointRadius,
                center.X + pointRadius, center.Y + pointRadius));
        }

        if (bounds is not { } surface)
        {
            return;
        }

        SurfaceBounds = surface;
        var palette = OverlayPalette.For(theme);
        var offset = new Vec2(surface.X, surface.Y);
        if (hasZone)
        {
            var shorter = Math.Min(target.Width, target.Height);
            Zone = new(new(target.X - offset.X, target.Y - offset.Y, target.Width, target.Height),
                Math.Min(8 * scale, shorter / 2.0), Math.Min(LineThickness, shorter), palette.ZoneSelected,
                showZoneLines ? palette.BlueText : null,
                new(_shadowColor, ShadowDeviation * scale, shadowOffset));
        }

        if (end is { } last)
        {
            Prediction = new(origin!.Value - offset, last - offset,
                new Vec2(Math.Floor(last.X), Math.Floor(last.Y)) - offset, pointRadius, palette.BlueLine,
                palette.BlueText);
        }
    }

    /// <summary>表示するモニターの作業領域。</summary>
    public PixelRect WorkArea { get; }
    /// <summary>配置先の区画。画面座標。</summary>
    public PixelRect Target { get; }
    /// <summary>配色を選んだテーマ。</summary>
    public OverlayTheme Theme { get; }
    /// <summary>モニターの拡大率。</summary>
    public double Scale { get; }
    /// <summary>区画の枠を描く設定。</summary>
    public bool ShowZoneLines { get; }
    /// <summary>予測線を描く設定。</summary>
    public bool ShowPredictionLine { get; }
    /// <summary>予測線の起点の指定。画面座標。</summary>
    public Vec2? Origin { get; }
    /// <summary>予測点の指定。画面座標。null は区画の中央。</summary>
    public Vec2? PredictionPoint { get; }

    /// <summary>描く内容をすべて含み、作業領域に切り詰めた画面座標の矩形。何も見えなければ寸法が 0。</summary>
    public PixelRect SurfaceBounds { get; }
    /// <summary>作業領域の中に描くものがないか。</summary>
    public bool IsEmpty => SurfaceBounds.Width == 0;
    /// <summary>枠と予測線の太さ。端数のにじみを避けるため整数にする。</summary>
    public double LineThickness { get; }
    /// <summary>破線の描画と空白の、それぞれの長さ。</summary>
    public double DashLength { get; }
    /// <summary>描く区画。作業領域と重ならなければ null。</summary>
    public ZonePreviewZone? Zone { get; }
    /// <summary>描く予測線。設定がオフか、座標が決まらなければ null。</summary>
    public ZonePreviewPrediction? Prediction { get; }

    /// <summary>作業領域と区画から描画内容を決める。</summary>
    public static ZonePreviewScene Create(PixelRect workArea, PixelRect target,
        OverlayTheme theme = OverlayTheme.Light, double scale = 1, bool showZoneLines = true,
        bool showPredictionLine = true, Vec2? origin = null, Vec2? prediction = null)
    {
        if (!double.IsFinite(scale) || scale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }

        return new(workArea, target, theme, scale, showZoneLines, showPredictionLine, origin, prediction);
    }

    private static bool IsFinite(Vec2 value) => double.IsFinite(value.X) && double.IsFinite(value.Y);

    // 整数に変える前に切り詰め、極端に遠い予測点でも桁あふれさせない。
    private static PixelRect? Clip(PixelRect area, double left, double top, double right, double bottom)
    {
        var x = (int)Math.Clamp(Math.Floor(left), area.X, area.Right);
        var y = (int)Math.Clamp(Math.Floor(top), area.Y, area.Bottom);
        var width = (int)Math.Clamp(Math.Ceiling(right), area.X, area.Right) - x;
        var height = (int)Math.Clamp(Math.Ceiling(bottom), area.Y, area.Bottom) - y;
        return width > 0 && height > 0 ? new(x, y, width, height) : null;
    }

    private static PixelRect? Union(PixelRect? first, PixelRect? second)
    {
        if (first is not { } a || second is not { } b)
        {
            return first ?? second;
        }

        var x = Math.Min(a.X, b.X);
        var y = Math.Min(a.Y, b.Y);
        return new(x, y, Math.Max(a.Right, b.Right) - x, Math.Max(a.Bottom, b.Bottom) - y);
    }
}
