using Snapwell.Core.Geometry;
using Snapwell.Core.Layout;

namespace Snapwell.Core.Overlay;

/// <summary>矩形の内側に収めた実線の枠。<see cref="Center"/> と <see cref="Radius"/> は線の中心を通る。</summary>
public sealed record LauncherSceneBorder(SceneRect Center, double Radius, double Thickness, OverlayColor Color);

/// <summary>一つの区画。矩形は作業領域の左上を原点とする。枠を描かないときは <see cref="Border"/> が null になる。</summary>
public sealed record LauncherSceneCell(PixelRect Bounds, double CornerRadius, OverlayColor FillColor, bool Selected,
    LauncherSceneBorder? Border);

/// <summary>
/// ランチャーのグリッド 1 回分の描画内容。寸法と配色は <see cref="OverlayPainter.PaintLauncher"/> にそろえ、
/// 全面の画素配列を作らずに描けるよう、作業領域の左上を原点とする物理ピクセルで持つ。
/// </summary>
public sealed class LauncherScene
{
    private const double LogicalCornerRadius = 8;

    private LauncherScene(ZoneSelection selection, OverlayTheme theme, double scale, bool showZoneLines)
    {
        var area = WorkArea = selection.WorkArea;
        Scale = scale;
        Palette = OverlayPalette.For(theme);
        Selection = Local(selection.Bounds, area);

        var plan = selection.Grid.Plan;
        var range = selection.Range;
        var radius = LogicalCornerRadius * scale;
        var cells = new List<LauncherSceneCell>(plan.Columns * plan.Rows);
        for (var row = 0; row < plan.Rows; row++)
        {
            for (var column = 0; column < plan.Columns; column++)
            {
                var bounds = Local(selection.Grid.CellRect(column, row), area);
                var selected = column >= range.Column && column < range.Column + range.Columns &&
                    row >= range.Row && row < range.Row + range.Rows;
                cells.Add(new(bounds, Math.Min(radius, Math.Min(bounds.Width, bounds.Height) / 2.0),
                    selected ? Palette.ZoneSelected : Palette.Cell, selected,
                    showZoneLines ? InnerBorder(bounds, 0, radius, Math.Max(1, scale),
                        selected ? Palette.BlueLine : Palette.CellBorder) : null));
            }
        }

        Cells = cells;
        // 区画の線を隠していても、キー操作の起点が分かるようカーソルの枠は残す。
        var inset = Math.Max(1, scale);
        CursorBorder = InnerBorder(Local(selection.Grid.CellRect(selection.Cursor.Column, selection.Cursor.Row), area),
            inset, Math.Max(0, radius - inset), Math.Max(1, 2 * scale), Palette.BlueText);
    }

    /// <summary>表示するモニターの作業領域。画面座標。</summary>
    public PixelRect WorkArea { get; }
    /// <summary>モニターの拡大率。</summary>
    public double Scale { get; }
    /// <summary>テーマから選んだ配色。</summary>
    public OverlayPalette Palette { get; }
    /// <summary>行優先の順に並ぶすべての区画。</summary>
    public IReadOnlyList<LauncherSceneCell> Cells { get; }
    /// <summary>内部の間隔を含む選択範囲の矩形。</summary>
    public PixelRect Selection { get; }
    /// <summary>カーソルのある区画の内側の枠。区画が小さくて収まらなければ null。</summary>
    public LauncherSceneBorder? CursorBorder { get; }

    /// <summary>選択と配色から描画内容を決める。</summary>
    public static LauncherScene Create(ZoneSelection selection, OverlayTheme theme, double scale, bool showZoneLines)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (!double.IsFinite(scale) || scale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }

        return new(selection, theme, scale, showZoneLines);
    }

    /// <summary>GPU の線は中心から両側へ広がるので、外側の辺を矩形に合わせた枠を中心線に直す。</summary>
    private static LauncherSceneBorder? InnerBorder(PixelRect bounds, double inset, double radius, double thickness,
        OverlayColor color)
    {
        var width = bounds.Width - 2 * inset;
        var height = bounds.Height - 2 * inset;
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var shorter = Math.Min(width, height);
        // 向かい合う線が重なるほど小さい区画では、半透明の色を二度重ねずに全体を塗る太さにする。
        var stroke = Math.Min(thickness, shorter / 2);
        var center = inset + stroke / 2;
        return new(new(bounds.X + center, bounds.Y + center, width - stroke, height - stroke),
            Math.Max(0, Math.Min(radius, shorter / 2) - stroke / 2), stroke, color);
    }

    private static PixelRect Local(PixelRect rect, PixelRect area) =>
        new(checked(rect.X - area.X), checked(rect.Y - area.Y), rect.Width, rect.Height);
}
