using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Snapwell.Core.Localization;
using Snapwell.Core.Overlay;
using Snapwell.Core.Physics;
using Snapwell.Core.Setup;
using Snapwell.Core.Wheel;
using Snapwell.Settings.Controls;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using Line = Microsoft.UI.Xaml.Shapes.Line;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;
using Shape = Microsoft.UI.Xaml.Shapes.Shape;

namespace Snapwell.Settings.Pages;

/// <summary>操作の挙動を示すミニプレビューと、チップのアイコン。</summary>
public sealed partial class WheelPage
{
    private const double PreviewWidth = 240;
    private const double PreviewHeight = 140;
    private const double TaskbarHeight = 10;
    private const double PinSize = 8;
    private const double IconWidth = 18;
    private const double IconHeight = 12;

    private static readonly UISettings _systemSettings = new();
    // 操作の前の、手前のウィンドウの標準の位置。座標は作業領域に対する割合。
    private static readonly Rect _home = new(0.22, 0.18, 0.5, 0.6);

    private readonly List<(Border Element, MiniWindow Window)> _miniWindows = [];
    // 1 枚目の作業領域と、横の割合が 1 以上の位置に足す画面の間の幅。
    private Rect _work;
    private double _screenGap;
    private DispatcherTimer? _hoverTimer;
    private FrameLoop? _previewLoop;
    private ScalarSpring? _progress;
    private Ellipse? _pin;
    private WheelAction _pending;
    private FrameworkElement? _anchor;

    /// <summary>1 枚のウィンドウの、操作の前後の位置と不透明度。</summary>
    private readonly record struct MiniWindow(Rect From, Rect To, bool Focus = false, double FromOpacity = 1,
        double ToOpacity = 1);

    private void InitializePreview()
    {
        // ホバーの待ち時間。動きそのものはばねで決める。
        _hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
        _hoverTimer.Tick += (_, _) =>
        {
            _hoverTimer.Stop();
            PlayPreview(_pending);
        };
        _previewLoop = new(StepPreview);
    }

    private void SchedulePreview(WheelAction action, FrameworkElement anchor)
    {
        CancelPreview();
        _pending = action;
        _anchor = anchor;
        _hoverTimer!.Start();
    }

    private void CancelPreview()
    {
        _hoverTimer!.Stop();
        _previewLoop!.Stop();
        PreviewPopup.IsOpen = false;
    }

    private void PlayPreview(WheelAction action)
    {
        BuildScene(action);
        // 読み取り専用などで対象が画面から外れていたら出さない。
        if (_anchor is not { IsLoaded: true } anchor)
        {
            return;
        }

        PlacePopup(anchor);
        if (action == WheelAction.None ||
            !SetupPresentation.IsMotionAllowed(_systemSettings.AnimationsEnabled, _session.Current.ReduceMotion))
        {
            Place(1);
            PreviewPopup.IsOpen = true;
            return;
        }

        // 臨界減衰なので跳ね返らない。値は進み具合 (0 から 1) で、静止の判定も同じ単位。
        _progress = new(1, 2.2, 1, 0.002, 0.02);
        _progress.Retarget(1);
        Place(0);
        PreviewPopup.IsOpen = true;
        _previewLoop!.Start();
    }

    // 対象を隠さない位置に出し、ページの内側に収める。一覧のチップは、ほかの操作を読めるように一覧の左へ出す。
    // 区画と、縦に積んだときのチップは下へ出し、収まらなければ上へ出す。
    private void PlacePopup(FrameworkElement anchor)
    {
        const double gap = 8;
        var target = anchor.TransformToVisual(Root)
            .TransformBounds(new(0, 0, anchor.ActualWidth, anchor.ActualHeight));
        var x = target.X + (target.Width - PreviewCard.Width) / 2;
        var y = target.Y + target.Height + gap;
        if (y + PreviewCard.Height > Root.ActualHeight - gap)
        {
            y = target.Y - gap - PreviewCard.Height;
        }

        var palette = Palette.TransformToVisual(Root).TransformPoint(new(0, 0));
        if (anchor is Button && Grid.GetColumn(Palette) == 1)
        {
            x = palette.X - gap - PreviewCard.Width;
            y = target.Y + (target.Height - PreviewCard.Height) / 2;
        }

        PreviewPopup.HorizontalOffset = Math.Clamp(x, gap, Math.Max(gap, Root.ActualWidth - PreviewCard.Width - gap));
        PreviewPopup.VerticalOffset = Math.Clamp(y, gap, Math.Max(gap, Root.ActualHeight - PreviewCard.Height - gap));
    }

    private bool StepPreview(double seconds)
    {
        var settled = _progress!.Advance(seconds);
        Place(_progress.Position);
        return !settled;
    }

    private void BuildScene(WheelAction action)
    {
        PreviewCanvas.Children.Clear();
        _miniWindows.Clear();
        _pin = null;
        PreviewCaption.Text = UiText.Current.Get(
            action == WheelAction.None ? "Wheel.Preview.Empty" : WheelLayout.TextKey(action));

        Rect[] screens = UsesTwoScreens(action)
            ? [new(0, 30, 116, 80), new(124, 30, 116, 80)]
            : [new(0, 0, PreviewWidth, PreviewHeight)];
        foreach (var screen in screens)
        {
            Add(new Border { Style = PageStyle("MiniScreenStyle") }, screen);
            Add(new Border { Style = PageStyle("MiniTaskbarStyle") },
                new(screen.X + 1, screen.Y + screen.Height - TaskbarHeight - 1, screen.Width - 2, TaskbarHeight));
        }

        var first = screens[0];
        _work = new(first.X + 4, first.Y + 4, first.Width - 8, first.Height - TaskbarHeight - 8);
        // 2 画面のときは、横の割合 0 から 1 を 1 枚目、1 から 2 を 2 枚目とする。
        _screenGap = screens.Length > 1 ? screens[1].X - first.X - _work.Width : 0;
        foreach (var window in Windows(action))
        {
            var element = new Border { Style = PageStyle("MiniWindowStyle") };
            if (window.Focus)
            {
                element.Child = new Border { Style = PageStyle("MiniFocusFillStyle"), Margin = new(2) };
            }

            _miniWindows.Add((element, window));
            PreviewCanvas.Children.Add(element);
        }

        if (action == WheelAction.ToggleTopMost)
        {
            _pin = new() { Style = PageStyle("MiniPinStyle"), Width = PinSize, Height = PinSize };
            PreviewCanvas.Children.Add(_pin);
        }
    }

    private void Add(FrameworkElement element, Rect bounds)
    {
        element.Width = bounds.Width;
        element.Height = bounds.Height;
        Canvas.SetLeft(element, bounds.X);
        Canvas.SetTop(element, bounds.Y);
        PreviewCanvas.Children.Add(element);
    }

    private void Place(double progress)
    {
        foreach (var (element, window) in _miniWindows)
        {
            double Mix(double from, double to) => from + (to - from) * progress;
            var gap = Mix(window.From.X >= 1 ? _screenGap : 0, window.To.X >= 1 ? _screenGap : 0);
            var bounds = new Rect(_work.X + Mix(window.From.X, window.To.X) * _work.Width + gap,
                _work.Y + Mix(window.From.Y, window.To.Y) * _work.Height,
                Math.Max(0, Mix(window.From.Width, window.To.Width) * _work.Width),
                Math.Max(0, Mix(window.From.Height, window.To.Height) * _work.Height));
            element.Width = bounds.Width;
            element.Height = bounds.Height;
            element.Opacity = Math.Clamp(Mix(window.FromOpacity, window.ToOpacity), 0, 1);
            Canvas.SetLeft(element, bounds.X);
            Canvas.SetTop(element, bounds.Y);
            if (window.Focus && _pin is { } pin)
            {
                pin.Opacity = Math.Clamp(progress, 0, 1);
                Canvas.SetLeft(pin, bounds.X + bounds.Width - PinSize / 2);
                Canvas.SetTop(pin, bounds.Y - PinSize / 2);
            }
        }
    }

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
            return [Move(_home, new(f.X0, f.Y0, f.X1 - f.X0, f.Y1 - f.Y0))];
        }

        var small = new Rect(0.04, 0.06, 0.4, 0.5);
        var middle = new Rect(0.3, 0.25, 0.4, 0.5);
        var large = new Rect(0.18, 0.12, 0.64, 0.76);
        const double third = 1.0 / 3;
        return action switch
        {
            WheelAction.TopLeftQuarter => [Move(_home, new(0, 0, 0.5, 0.5))],
            WheelAction.TopRightQuarter => [Move(_home, new(0.5, 0, 0.5, 0.5))],
            WheelAction.BottomLeftQuarter => [Move(_home, new(0, 0.5, 0.5, 0.5))],
            WheelAction.BottomRightQuarter => [Move(_home, new(0.5, 0.5, 0.5, 0.5))],
            WheelAction.Fill => [Move(_home, new(0, 0, 1, 1))],
            WheelAction.Center => [Move(small, large)],
            WheelAction.CenterKeepSize => [Move(small, middle)],
            WheelAction.GrowUniform => [Move(middle, large)],
            WheelAction.ShrinkUniform => [Move(large, middle)],
            WheelAction.Restore => [Move(new(0.5, 0, 0.5, 1), _home)],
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
                [Still(new(0.4, 0.3, 0.48, 0.6)), new(_home, new(0.14, 0.12, 0.48, 0.6), true, 0.35)],
            WheelAction.Minimize => [new(_home, new(0.44, 0.98, 0.12, 0.06), true, 1, 0)],
            WheelAction.CloseWindow => [new(_home, new(0.37, 0.4, 0.2, 0.16), true, 1, 0)],
            WheelAction.OpenLauncher =>
            [
                new(_home, _home, true),
                .. Enumerable.Range(0, 12).Select(i =>
                {
                    var cell = new Rect(0.14 + i % 4 * 0.185, 0.14 + i / 4 * 0.25, 0.165, 0.22);
                    return new MiniWindow(new(cell.X, cell.Y + 0.1, cell.Width, cell.Height), cell, false, 0);
                }),
            ],
            _ => [new(_home, _home, true)],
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
            WheelAction.OpenLauncher => ([], cells),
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
        static Rect Inner(double x, double y, double width, double height) =>
            new(1.5 + x * 15, 1.5 + y * 9, width * 15, height * 9);
        if (PresetId(action) is { } id)
        {
            var preset = LauncherPreset.All.First(preset => preset.Id == id);
            var bounds = Inner(preset.X0, preset.Y0, preset.X1 - preset.X0, preset.Y1 - preset.Y0);
            if (preset.KeepSize)
            {
                AddOutline(icon, bounds, true);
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
            icon.Children.Add(new Line { X1 = 6, Y1 = 3, X2 = 12, Y2 = 9, Tag = "IconLine" });
            icon.Children.Add(new Line { X1 = 12, Y1 = 3, X2 = 6, Y2 = 9, Tag = "IconLine" });
        }
        else if (action == WheelAction.None)
        {
            AddOutline(icon, Inner(0.2, 0.17, 0.6, 0.66), true);
        }

        return icon;
    }

    private static void AddOutline(Canvas icon, Rect bounds, bool dashed = false)
    {
        var shape = Block(icon, bounds, "IconFrame");
        if (dashed)
        {
            shape.StrokeDashArray = [1.5, 1];
        }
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
