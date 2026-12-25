using Snapwell.Core.Geometry;
using Snapwell.Core.Layout;
using Snapwell.Core.Overlay;

namespace Snapwell.Core.Tests.Overlay;

/// <summary>GPU で描くランチャーのグリッドの座標・配色・枠を、画素で描く経路と照合する。</summary>
public sealed class LauncherSceneTests
{
    /// <summary>描画内容を同じ順序で重ねると、画素で描く経路と一致する。</summary>
    [Theory]
    [InlineData(OverlayTheme.Light, 1.0, true)]
    [InlineData(OverlayTheme.Dark, 1.0, false)]
    [InlineData(OverlayTheme.Light, 1.25, true)]
    [InlineData(OverlayTheme.Dark, 1.5, true)]
    [InlineData(OverlayTheme.Light, 1.5, false)]
    [InlineData(OverlayTheme.Dark, 2.0, true)]
    public void SceneMatchesRasterLauncher(OverlayTheme theme, double scale, bool showZoneLines)
    {
        var selection = new ZoneSelection(new(-700, -90, 720, 480), new(6, 4), new(9, 7))
            .Select(new(1, 1), new(3, 2));
        var expected = OverlayPainter.Launcher(selection, theme, scale, showZoneLines);
        var actual = Paint(LauncherScene.Create(selection, theme, scale, showZoneLines));
        // 中心線と内外の差で求めた被覆率は、浮動小数点の丸めだけが違う。
        Assert.All(expected.Pixels.Zip(actual.Pixels), pair => Assert.InRange(pair.First - pair.Second, -1, 1));
    }

    /// <summary>角丸・枠・カーソルの寸法が拡大率に従う。</summary>
    [Theory]
    [InlineData(1.0, 8, 1, 2)]
    [InlineData(1.5, 12, 1.5, 3)]
    [InlineData(2.0, 16, 2, 4)]
    [InlineData(0.5, 4, 1, 1)]
    public void DimensionsScaleWithDpi(double scale, double radius, double border, double cursor)
    {
        var selection = new ZoneSelection(new(0, 0, 1200, 800), new(6, 4), new(8, 8));
        var scene = LauncherScene.Create(selection, OverlayTheme.Light, scale, true);
        Assert.Equal(scale, scene.Scale);
        Assert.All(scene.Cells, cell =>
        {
            Assert.Equal(radius, cell.CornerRadius);
            Assert.Equal(border, cell.Border!.Thickness);
            Assert.Equal(radius - border / 2, cell.Border.Radius);
            Assert.Equal(new SceneRect(cell.Bounds.X + border / 2, cell.Bounds.Y + border / 2,
                cell.Bounds.Width - border, cell.Bounds.Height - border), cell.Border.Center);
        });
        var inset = Math.Max(1, scale);
        Assert.Equal(cursor, scene.CursorBorder!.Thickness);
        Assert.Equal(radius - inset - cursor / 2, scene.CursorBorder.Radius);
        Assert.Equal(scene.Cells[0].Bounds.X + inset + cursor / 2, scene.CursorBorder.Center.X);
    }

    /// <summary>選択範囲の区画だけが選択色になり、範囲の外は通常の色のまま残る。</summary>
    [Theory]
    [InlineData(OverlayTheme.Light)]
    [InlineData(OverlayTheme.Dark)]
    public void OnlySelectedCellsUseSelectionColors(OverlayTheme theme)
    {
        // 終点から始点へ戻る選択でも、範囲を正規化する。
        var selection = new ZoneSelection(new(0, 0, 1200, 800), new(6, 4), new(8, 8)).Select(new(3, 2), new(2, 1));
        var scene = LauncherScene.Create(selection, theme, 1, true);
        var palette = OverlayPalette.For(theme);
        Assert.Equal(palette, scene.Palette);
        Assert.Equal(24, scene.Cells.Count);
        for (var index = 0; index < scene.Cells.Count; index++)
        {
            var (column, row) = (index % 6, index / 6);
            var cell = scene.Cells[index];
            var selected = column is 2 or 3 && row is 1 or 2;
            Assert.Equal(selection.Grid.CellRect(column, row), cell.Bounds);
            Assert.Equal(selected, cell.Selected);
            Assert.Equal(selected ? palette.ZoneSelected : palette.Cell, cell.FillColor);
            Assert.Equal(selected ? palette.BlueLine : palette.CellBorder, cell.Border!.Color);
        }

        Assert.Equal(selection.Bounds, scene.Selection);
        Assert.Equal(palette.BlueText, scene.CursorBorder!.Color);
    }

    /// <summary>区画の線の設定は区画の枠だけを消し、塗りとカーソルの枠を残す。</summary>
    [Fact]
    public void HiddenZoneLinesKeepFillAndCursor()
    {
        var selection = new ZoneSelection(new(0, 0, 1200, 800), new(6, 4), new(8, 8));
        var shown = LauncherScene.Create(selection, OverlayTheme.Dark, 1.5, true);
        var hidden = LauncherScene.Create(selection, OverlayTheme.Dark, 1.5, false);
        Assert.All(hidden.Cells, cell => Assert.Null(cell.Border));
        Assert.Equal(shown.Cells.Select(cell => cell.FillColor), hidden.Cells.Select(cell => cell.FillColor));
        Assert.Equal(shown.CursorBorder, hidden.CursorBorder);
    }

    /// <summary>主モニターの左上に置いたモニターでも、描画の座標は作業領域の左上から測る。</summary>
    [Fact]
    public void NegativeWorkAreaBecomesLocalCoordinates()
    {
        var origin = new ZoneSelection(new(0, 0, 1440, 900), new(8, 8), new(12, 6)).Select(new(1, 2), new(4, 5));
        var moved = new ZoneSelection(new(-2880, -300, 1440, 900), new(8, 8), new(12, 6)).Select(new(1, 2), new(4, 5));
        var expected = LauncherScene.Create(origin, OverlayTheme.Light, 1.5, true);
        var actual = LauncherScene.Create(moved, OverlayTheme.Light, 1.5, true);
        Assert.Equal(new PixelRect(-2880, -300, 1440, 900), actual.WorkArea);
        Assert.Equal(expected.Cells, actual.Cells);
        Assert.Equal(expected.Selection, actual.Selection);
        Assert.Equal(expected.CursorBorder, actual.CursorBorder);
    }

    /// <summary>枠の太さより小さい区画でも、線を重ねず、外へ出さない。</summary>
    [Fact]
    public void TinyCellsShrinkBordersAndDropCursor()
    {
        var selection = new ZoneSelection(new(0, 0, 12, 6), new(12, 6), new(0, 0));
        var scene = LauncherScene.Create(selection, OverlayTheme.Light, 2, true);
        Assert.All(scene.Cells, cell =>
        {
            Assert.Equal(.5, cell.CornerRadius);
            Assert.Equal(new SceneRect(cell.Bounds.X + .25, cell.Bounds.Y + .25, .5, .5), cell.Border!.Center);
            Assert.Equal(.5, cell.Border.Thickness);
        });
        Assert.Null(scene.CursorBorder);
    }

    /// <summary>有限の正の拡大率だけを受け付ける。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidScaleIsRejected(double scale) => Assert.Throws<ArgumentOutOfRangeException>(() =>
        LauncherScene.Create(new(new(0, 0, 100, 100), new(2, 2), new(0, 0)), OverlayTheme.Light, scale, true));

    private static OverlayFrame Paint(LauncherScene scene)
    {
        var frame = OverlayPainter.Create(scene.WorkArea.Width, scene.WorkArea.Height);
        OverlayPainter.Fill(frame, new(0, 0, frame.Width, frame.Height), scene.Palette.Dim);
        void Stroke(LauncherSceneBorder border) => OverlayPainter.DrawRounded(frame,
            new(border.Center.X, border.Center.Y), new(border.Center.Width, border.Center.Height), border.Color,
            border.Radius, border.Thickness);
        foreach (var cell in scene.Cells)
        {
            OverlayPainter.DrawRounded(frame, new(cell.Bounds.X, cell.Bounds.Y),
                new(cell.Bounds.Width, cell.Bounds.Height), cell.FillColor, cell.CornerRadius);
            if (cell.Border is { } border)
            {
                Stroke(border);
            }
        }

        Stroke(scene.CursorBorder!);
        return frame;
    }
}
