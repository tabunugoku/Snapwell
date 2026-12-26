using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Snapwell.Core.Localization;
using Snapwell.Core.Overlay;
using Snapwell.Core.Wheel;
using Snapwell.Settings.Controls;
using Windows.Foundation;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using Line = Microsoft.UI.Xaml.Shapes.Line;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;
using Shape = Microsoft.UI.Xaml.Shapes.Shape;

namespace Snapwell.Settings.Pages;

/// <summary>操作の挙動を示すミニプレビューと、チップのアイコン。</summary>
public sealed partial class WheelPage
{
    private const double IconWidth = 18;
    private const double IconHeight = 12;

    private ActionPreviewPopup? _preview;

    private void InitializePreview() => _preview = new(Root, () => _session.Current.ReduceMotion);

    // 一覧のチップは、ほかの操作を読めるように一覧の左へ出す。区画と、縦に積んだときのチップは下か上へ出す。
    private void SchedulePreview(WheelAction action, FrameworkElement anchor) => _preview!.Schedule(
        () => Scene(action), anchor, anchor is Button && Grid.GetColumn(Palette) == 1 ? Palette : null);

    private void CancelPreview() => _preview!.Cancel();

    private static PreviewScene Scene(WheelAction action) => new(
        UiText.Current.Get(action == WheelAction.None ? "Wheel.Preview.Empty" : WheelLayout.TextKey(action)),
        Windows(action), UsesTwoScreens(action), action == WheelAction.ToggleTopMost, action == WheelAction.None);

    private static bool UsesTwoScreens(WheelAction action) => action is WheelAction.NextMonitor or
        WheelAction.PreviousMonitor or WheelAction.ArrangeAllMonitors;

    private static MiniWindow Move(Rect from, Rect to) => new(from, to, true);

    private static MiniWindow Still(Rect at) => new(at, at);

    private static MiniWindow[] Arrange(params Rect[] targets)
    {
        Rect[] scattered =
        [
            new(0.08, 0.1, 0.42, 0.5), new(0.3, 0.3, 0.42, 0.5),
            new(0.5, 0.14, 0.42, 0.5), new(0.18, 0.42, 0.42, 0.5),
        ];
        return [.. targets.Select((target, i) => new MiniWindow(scattered[i], target, i == 0))];
    }

    private static MiniWindow[] Windows(WheelAction action)
    {
        if (WheelLayout.Fractions(action, WheelSplitRatio.OneHalf) is { } f)
        {
            return [Move(PreviewScene.Home, new(f.X0, f.Y0, f.X1 - f.X0, f.Y1 - f.Y0))];
        }

        var home = PreviewScene.Home;
        var small = PreviewScene.Small;
        var middle = PreviewScene.Middle;
        var large = new Rect(0.18, 0.12, 0.64, 0.76);
        const double third = 1.0 / 3;
        return action switch
        {
            WheelAction.TopLeftQuarter => [Move(home, new(0, 0, 0.5, 0.5))],
            WheelAction.TopRightQuarter => [Move(home, new(0.5, 0, 0.5, 0.5))],
            WheelAction.BottomLeftQuarter => [Move(home, new(0, 0.5, 0.5, 0.5))],
            WheelAction.BottomRightQuarter => [Move(home, new(0.5, 0.5, 0.5, 0.5))],
            WheelAction.Fill => [Move(home, new(0, 0, 1, 1))],
            WheelAction.Center => [Move(small, large)],
            WheelAction.CenterKeepSize => [Move(small, middle)],
            WheelAction.GrowUniform => [Move(middle, large)],
            WheelAction.ShrinkUniform => [Move(large, middle)],
            WheelAction.Restore => [Move(new(0.5, 0, 0.5, 1), home)],
            WheelAction.NextMonitor => [Move(new(0.18, 0.18, 0.64, 0.64), new(1.18, 0.18, 0.64, 0.64))],
            WheelAction.PreviousMonitor => [Move(new(1.18, 0.18, 0.64, 0.64), new(0.18, 0.18, 0.64, 0.64))],
            WheelAction.SnapAdjacentLeft =>
                [Still(new(0.05, 0.2, 0.3, 0.6)), Move(new(0.62, 0.25, 0.3, 0.5), new(0.35, 0.25, 0.3, 0.5))],
            WheelAction.SnapAdjacentRight =>
                [Still(new(0.65, 0.2, 0.3, 0.6)), Move(new(0.08, 0.25, 0.3, 0.5), new(0.35, 0.25, 0.3, 0.5))],
            WheelAction.SnapAdjacentUp =>
                [Still(new(0.2, 0.04, 0.6, 0.32)), Move(new(0.3, 0.64, 0.4, 0.32), new(0.3, 0.36, 0.4, 0.32))],
            WheelAction.SnapAdjacentDown =>
                [Still(new(0.2, 0.64, 0.6, 0.32)), Move(new(0.3, 0.04, 0.4, 0.32), new(0.3, 0.32, 0.4, 0.32))],
            WheelAction.Thirds or WheelAction.ArrangeColumns => Arrange(new(0, 0, third, 1),
                new(third, 0, third, 1), new(2 * third, 0, third, 1)),
            WheelAction.ArrangeRows => Arrange(new(0, 0, 1, third), new(0, third, 1, third),
                new(0, 2 * third, 1, third)),
            WheelAction.DisplayLayouts or WheelAction.ArrangeGrid => Arrange(new(0, 0, 0.5, 0.5),
                new(0.5, 0, 0.5, 0.5), new(0, 0.5, 0.5, 0.5), new(0.5, 0.5, 0.5, 0.5)),
            WheelAction.ArrangeMainAndStack => Arrange(new(0, 0, 0.6, 1), new(0.6, 0, 0.4, 0.5),
                new(0.6, 0.5, 0.4, 0.5)),
            WheelAction.ArrangeAllMonitors => Arrange(new(0, 0, 0.5, 1), new(0.5, 0, 0.5, 1), new(1, 0, 0.5, 1),
                new(1.5, 0, 0.5, 1)),
            WheelAction.ToggleTopMost =>
                [Still(new(0.4, 0.3, 0.48, 0.6)), new(home, new(0.14, 0.12, 0.48, 0.6), true, 0.35)],
            WheelAction.Minimize => [new(home, new(0.44, 0.98, 0.12, 0.06), true, 1, 0)],
            WheelAction.CloseWindow => [new(home, new(0.37, 0.4, 0.2, 0.16), true, 1, 0)],
            WheelAction.OpenLauncher =>
            [
                new(home, home, true),
                .. Enumerable.Range(0, 12).Select(i =>
                {
                    var cell = new Rect(0.14 + i % 4 * 0.185, 0.14 + i / 4 * 0.25, 0.165, 0.22);
                    return new MiniWindow(new(cell.X, cell.Y + 0.1, cell.Width, cell.Height), cell, false, 0);
                }),
            ],
            _ => [new(home, home, true)],
        };
    }

    // ランチャーにある操作は、同じ割合の塗り (サイズ維持は破線) で描く。
    private static string? PresetId(WheelAction action) => action switch
    {
        WheelAction.TopHalf => "top",
        WheelAction.BottomHalf => "bottom",
        WheelAction.LeftHalf => "left",
        WheelAction.RightHalf => "right",
        WheelAction.TopLeftQuarter => "tl",
        WheelAction.TopRightQuarter => "tr",
        WheelAction.BottomLeftQuarter => "bl",
        WheelAction.BottomRightQuarter => "br",
        WheelAction.LeftThird => "l3",
        WheelAction.CenterThird => "c3",
        WheelAction.RightThird => "r3",
        WheelAction.LeftTwoThirds => "l23",
        WheelAction.RightTwoThirds => "r23",
        WheelAction.Center => "center",
        WheelAction.CenterKeepSize => "centerKeep",
        WheelAction.Fill => "max",
        _ => null,
    };

    // ランチャーに無い操作の形。座標は画面枠の内側に対する割合。
    private static (Rect[] Fills, Rect[] Outlines) Shapes(WheelAction action)
    {
        const double third = 1.0 / 3;
        Rect[] columns = [new(0, 0, 0.28, 1), new(0.36, 0, 0.28, 1), new(0.72, 0, 0.28, 1)];
        Rect[] cells = [new(0, 0, 0.45, 0.44), new(0.55, 0, 0.45, 0.44), new(0, 0.56, 0.45, 0.44),
            new(0.55, 0.56, 0.45, 0.44)];
        return action switch
        {
            WheelAction.GrowUniform => ([new(0.2, 0.42, 0.6, 0.16), new(0.43, 0.14, 0.14, 0.72)], []),
            WheelAction.ShrinkUniform => ([new(0.2, 0.42, 0.6, 0.16)], []),
            WheelAction.Restore => ([new(0.08, 0.34, 0.52, 0.58)], [new(0.34, 0.06, 0.6, 0.66)]),
            WheelAction.SnapAdjacentLeft => ([new(0.4, 0.17, 0.4, 0.66)], [new(0, 0, 0.4, 1)]),
            WheelAction.SnapAdjacentRight => ([new(0.2, 0.17, 0.4, 0.66)], [new(0.6, 0, 0.4, 1)]),
            WheelAction.SnapAdjacentUp => ([new(0.25, 0.44, 0.5, 0.45)], [new(0, 0, 1, 0.44)]),
            WheelAction.SnapAdjacentDown => ([new(0.25, 0.11, 0.5, 0.45)], [new(0, 0.56, 1, 0.44)]),
            WheelAction.Thirds => ([columns[0], columns[2]], [columns[1]]),
            WheelAction.ArrangeColumns => (columns, []),
            WheelAction.ArrangeRows => ([new(0, 0, 1, third - 0.08), new(0, third + 0.04, 1, third - 0.08),
                new(0, 2 * third + 0.08, 1, third - 0.08)], []),
            WheelAction.DisplayLayouts => ([cells[0], cells[3]], [cells[1], cells[2]]),
            WheelAction.ArrangeGrid => (cells, []),
            WheelAction.ArrangeMainAndStack => ([new(0, 0, 0.56, 1), cells[1], cells[3]], []),
            WheelAction.ToggleTopMost => ([new(0.62, 0, 0.3, 0.42)], [new(0.08, 0.2, 0.68, 0.8)]),
            WheelAction.Minimize => ([new(0.2, 0.76, 0.6, 0.18)], []),
            _ => ([], []),
        };
    }

    private Canvas Icon(WheelAction action)
    {
        var icon = new Canvas { Width = IconWidth, Height = IconHeight, VerticalAlignment = VerticalAlignment.Center };
        if (UsesTwoScreens(action))
        {
            AddOutline(icon, new(0.5, 0.5, 8, 11));
            AddOutline(icon, new(9.5, 0.5, 8, 11));
            Rect[] blocks = action switch
            {
                WheelAction.NextMonitor => [new(11.5, 3.5, 4, 5)],
                WheelAction.PreviousMonitor => [new(2.5, 3.5, 4, 5)],
                _ => [new(2, 2, 2, 8), new(5, 2, 2, 8), new(11, 2, 2, 8), new(14, 2, 2, 8)],
            };
            foreach (var block in blocks)
            {
                AddFill(icon, block);
            }

            return icon;
        }

        AddOutline(icon, new(0.5, 0.5, 17, 11));
        if (action == WheelAction.OpenLauncher)
        {
            // サイドバーのランチャーと同じ、上の帯と左の欄を持つウィンドウ。
            AddLine(icon, 0.5, 3.5, 17.5, 3.5);
            AddLine(icon, 6, 3.5, 6, 11.5);
            return icon;
        }

        static Rect Inner(double x, double y, double width, double height) =>
            new(1.5 + x * 15, 1.5 + y * 9, width * 15, height * 9);
        if (PresetId(action) is { } id)
        {
            var preset = LauncherPreset.All.First(preset => preset.Id == id);
            var bounds = Inner(preset.X0, preset.Y0, preset.X1 - preset.X0, preset.Y1 - preset.Y0);
            if (preset.KeepSize)
            {
                // 角の丸みはランチャーの破線に合わせる。外枠の 1.5 のままだと小さい矩形が丸くつぶれる。
                var kept = AddOutline(icon, bounds, true);
                kept.RadiusX = kept.RadiusY = 0.5;
            }
            else
            {
                AddFill(icon, bounds);
            }

            return icon;
        }

        var (fills, outlines) = Shapes(action);
        foreach (var shape in outlines)
        {
            AddOutline(icon, Inner(shape.X, shape.Y, shape.Width, shape.Height));
        }

        foreach (var shape in fills)
        {
            AddFill(icon, Inner(shape.X, shape.Y, shape.Width, shape.Height));
        }

        if (action == WheelAction.CloseWindow)
        {
            AddLine(icon, 6, 3, 12, 9);
            AddLine(icon, 12, 3, 6, 9);
        }
        else if (action == WheelAction.None)
        {
            // 禁止マーク。線の中心が中心 (9, 6)、半径 3 に乗るよう、外形は線の太さだけ広げる。
            var ring = new Ellipse { Width = 7, Height = 7, Tag = "IconRing" };
            Canvas.SetLeft(ring, 5.5);
            Canvas.SetTop(ring, 2.5);
            icon.Children.Add(ring);
            AddLine(icon, 6.9, 8.1, 11.1, 3.9);
        }

        return icon;
    }

    private static void AddLine(Canvas icon, double x1, double y1, double x2, double y2) =>
        icon.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Tag = "IconLine" });

    private static Rectangle AddOutline(Canvas icon, Rect bounds, bool dashed = false)
    {
        var shape = Block(icon, bounds, "IconFrame");
        if (dashed)
        {
            shape.StrokeDashArray = [1.5, 1];
        }

        return shape;
    }

    private static void AddFill(Canvas icon, Rect bounds)
    {
        var shape = Block(icon, bounds, "IconFill");
        shape.RadiusX = shape.RadiusY = 0.5;
    }

    private static Rectangle Block(Canvas icon, Rect bounds, string kind)
    {
        var shape = new Rectangle { Width = bounds.Width, Height = bounds.Height, Tag = kind };
        Canvas.SetLeft(shape, bounds.X);
        Canvas.SetTop(shape, bounds.Y);
        icon.Children.Add(shape);
        return shape;
    }

    private void StyleIcon(Canvas icon, bool selected)
    {
        foreach (var shape in icon.Children.OfType<Shape>())
        {
            shape.Style = PageStyle((string)shape.Tag + (selected ? "SelectedStyle" : "Style"));
        }
    }
}
