using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Snapwell.Core.Physics;
using Snapwell.Core.Setup;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;

namespace Snapwell.Settings.Controls;

/// <summary>1 枚のウィンドウの、操作の前後の位置 (作業領域に対する割合) と不透明度。</summary>
internal readonly record struct MiniWindow(Rect From, Rect To, bool Focus = false, double FromOpacity = 1,
    double ToOpacity = 1);

/// <summary>プレビューに出す場面。Still は動きの無い場面。</summary>
internal sealed record PreviewScene(string Caption, IReadOnlyList<MiniWindow> Windows, bool TwoScreens = false,
    bool Pin = false, bool Still = false)
{
    /// <summary>操作の前の、手前のウィンドウの標準の位置。</summary>
    public static Rect Home { get; } = new(0.22, 0.18, 0.5, 0.6);

    /// <summary>左上に寄せた小さいウィンドウ。</summary>
    public static Rect Small { get; } = new(0.04, 0.06, 0.4, 0.5);

    /// <summary>Small と同じ大きさの、中央のウィンドウ。</summary>
    public static Rect Middle { get; } = new(0.3, 0.25, 0.4, 0.5);
}

/// <summary>ホバーの間だけ対象の近くに出す、操作の動きのプレビュー。入力もフォーカスも受け取らない。</summary>
internal sealed class ActionPreviewPopup
{
    private const double CardWidth = 266;
    private const double CardHeight = 194;
    private const double PreviewWidth = 240;
    private const double PreviewHeight = 140;
    private const double TaskbarHeight = 10;
    private const double PinSize = 8;

    // テーマの切り替えに追従するよう、色は Style の ThemeResource で持つ。
    private const string StylesXaml = """
        <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <Style x:Key="Card" TargetType="Border">
                <Setter Property="Background" Value="{ThemeResource SnapwellSurfaceBrush}" />
                <Setter Property="BorderBrush" Value="{ThemeResource SnapwellBorderStrongBrush}" />
                <Setter Property="BorderThickness" Value="1" />
                <Setter Property="CornerRadius" Value="8" />
                <Setter Property="Padding" Value="12" />
            </Style>
            <Style x:Key="Screen" TargetType="Border">
                <Setter Property="Background" Value="{ThemeResource SnapwellSurface2Brush}" />
                <Setter Property="BorderBrush" Value="{ThemeResource SnapwellBorderStrongBrush}" />
                <Setter Property="BorderThickness" Value="1" />
                <Setter Property="CornerRadius" Value="4" />
            </Style>
            <Style x:Key="Taskbar" TargetType="Border">
                <Setter Property="Background" Value="{ThemeResource SnapwellSurfaceBrush}" />
                <Setter Property="BorderBrush" Value="{ThemeResource SnapwellBorderBrush}" />
                <Setter Property="BorderThickness" Value="0,1,0,0" />
            </Style>
            <Style x:Key="Window" TargetType="Border">
                <Setter Property="Background" Value="{ThemeResource SnapwellSurfaceBrush}" />
                <Setter Property="BorderBrush" Value="{ThemeResource SnapwellBorderStrongBrush}" />
                <Setter Property="BorderThickness" Value="1" />
                <Setter Property="CornerRadius" Value="3" />
            </Style>
            <Style x:Key="FocusFill" TargetType="Border">
                <Setter Property="Background" Value="{ThemeResource SnapwellBlueBackgroundBrush}" />
                <Setter Property="BorderBrush" Value="{ThemeResource SnapwellBlueTextBrush}" />
                <Setter Property="BorderThickness" Value="1" />
                <Setter Property="CornerRadius" Value="2" />
            </Style>
            <Style x:Key="Pin" TargetType="Ellipse">
                <Setter Property="Fill" Value="{ThemeResource SnapwellInkBrush}" />
            </Style>
        </ResourceDictionary>
        """;

    private static readonly UISettings _systemSettings = new();

    private readonly Panel _host;
    private readonly Func<bool> _reduceMotion;
    private readonly Popup _popup;
    private readonly Canvas _canvas;
    private readonly TextBlock _caption;
    private readonly Style _screenStyle;
    private readonly Style _taskbarStyle;
    private readonly Style _windowStyle;
    private readonly Style _focusStyle;
    private readonly Style _pinStyle;
    private readonly DispatcherTimer _hoverTimer;
    private readonly FrameLoop _loop;
    private readonly List<(Border Element, MiniWindow Window)> _windows = [];
    // 1 枚目の作業領域と、横の割合が 1 以上の位置に足す画面の間の幅。
    private Rect _work;
    private double _screenGap;
    private ScalarSpring? _progress;
    private Ellipse? _pin;
    private Func<PreviewScene>? _scene;
    private FrameworkElement? _anchor;
    private FrameworkElement? _leftOf;

    /// <summary>host の左上を原点にして出す。host が画面から外れたら閉じる。</summary>
    public ActionPreviewPopup(Panel host, Func<bool> reduceMotion)
    {
        _host = host;
        _reduceMotion = reduceMotion;
        // 解析やリソースの失敗がホバーまで隠れないように、ここで読み込んでおく。
        var styles = (ResourceDictionary)XamlReader.Load(StylesXaml);
        _screenStyle = (Style)styles["Screen"];
        _taskbarStyle = (Style)styles["Taskbar"];
        _windowStyle = (Style)styles["Window"];
        _focusStyle = (Style)styles["FocusFill"];
        _pinStyle = (Style)styles["Pin"];

        _canvas = new() { Width = PreviewWidth, Height = PreviewHeight };
        _caption = new()
        {
            Width = PreviewWidth,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Style = (Style)Application.Current.Resources["SnapwellRowDescriptionStyle"],
        };
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(_canvas);
        content.Children.Add(_caption);
        var card = new Border
        {
            Child = content,
            Width = CardWidth,
            Height = CardHeight,
            IsHitTestVisible = false,
            Style = (Style)styles["Card"],
        };
        _popup = new()
        {
            Child = card,
            IsHitTestVisible = false,
            ShouldConstrainToRootBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        host.Children.Add(_popup);

        // ホバーの待ち時間。動きそのものはばねで決める。
        _hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
        _hoverTimer.Tick += (_, _) =>
        {
            _hoverTimer.Stop();
            Play();
        };
        _loop = new(Step);
        host.Unloaded += (_, _) => Cancel();
    }

    /// <summary>trigger のホバーで出し、離れる・押す・外れると閉じる。</summary>
    public void Attach(FrameworkElement trigger, Func<PreviewScene> scene)
    {
        trigger.PointerEntered += (_, _) => Schedule(scene, trigger);
        trigger.PointerExited += (_, _) => Cancel();
        // 子の CheckBox や Button は押下を処理済みにするので、処理済みも受け取る。
        trigger.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Cancel()), true);
        trigger.Unloaded += (_, _) =>
        {
            // 作り直しで外れた古い要素の通知が、次の対象の予約を消さないようにする。
            if (_anchor == trigger)
            {
                Cancel();
            }
        };
    }

    /// <summary>待ち時間の後に出すように予約する。leftOf を渡すと、その要素の左に出す。</summary>
    public void Schedule(Func<PreviewScene> scene, FrameworkElement anchor, FrameworkElement? leftOf = null)
    {
        Cancel();
        _scene = scene;
        _anchor = anchor;
        _leftOf = leftOf;
        _hoverTimer.Start();
    }

    /// <summary>予約と表示を取り消す。</summary>
    public void Cancel()
    {
        _hoverTimer.Stop();
        _loop.Stop();
        _popup.IsOpen = false;
        _anchor = null;
    }

    private void Play()
    {
        // 読み取り専用などで対象が画面から外れていたら出さない。
        if (_anchor is not { IsLoaded: true } anchor || _scene is null)
        {
            return;
        }

        var scene = _scene();
        Build(scene);
        PlacePopup(anchor);
        if (scene.Still || !SetupPresentation.IsMotionAllowed(_systemSettings.AnimationsEnabled, _reduceMotion()))
        {
            Place(1);
            _popup.IsOpen = true;
            return;
        }

        // 臨界減衰なので跳ね返らない。値は進み具合 (0 から 1) で、静止の判定も同じ単位。
        _progress = new(1, 2.2, 1, 0.002, 0.02);
        _progress.Retarget(1);
        Place(0);
        _popup.IsOpen = true;
        _loop.Start();
    }

    // 対象を隠さないように下へ出し、収まらなければ上へ出して、host の内側に収める。
    // leftOf があるときは、ほかの項目を読めるようにその左へ出す。
    private void PlacePopup(FrameworkElement anchor)
    {
        const double gap = 8;
        var target = anchor.TransformToVisual(_host)
            .TransformBounds(new(0, 0, anchor.ActualWidth, anchor.ActualHeight));
        var x = target.X + (target.Width - CardWidth) / 2;
        var y = target.Y + target.Height + gap;
        if (y + CardHeight > _host.ActualHeight - gap)
        {
            y = target.Y - gap - CardHeight;
        }

        if (_leftOf is { } side)
        {
            x = side.TransformToVisual(_host).TransformPoint(new(0, 0)).X - gap - CardWidth;
            y = target.Y + (target.Height - CardHeight) / 2;
        }

        _popup.HorizontalOffset = Math.Clamp(x, gap, Math.Max(gap, _host.ActualWidth - CardWidth - gap));
        _popup.VerticalOffset = Math.Clamp(y, gap, Math.Max(gap, _host.ActualHeight - CardHeight - gap));
    }

    private bool Step(double seconds)
    {
        var settled = _progress!.Advance(seconds);
        Place(_progress.Position);
        return !settled;
    }

    private void Build(PreviewScene scene)
    {
        _canvas.Children.Clear();
        _windows.Clear();
        _pin = null;
        _caption.Text = scene.Caption;

        Rect[] screens = scene.TwoScreens
            ? [new(0, 30, 116, 80), new(124, 30, 116, 80)]
            : [new(0, 0, PreviewWidth, PreviewHeight)];
        foreach (var screen in screens)
        {
            Add(new Border { Style = _screenStyle }, screen);
            Add(new Border { Style = _taskbarStyle },
                new(screen.X + 1, screen.Y + screen.Height - TaskbarHeight - 1, screen.Width - 2, TaskbarHeight));
        }

        var first = screens[0];
        _work = new(first.X + 4, first.Y + 4, first.Width - 8, first.Height - TaskbarHeight - 8);
        // 2 画面のときは、横の割合 0 から 1 を 1 枚目、1 から 2 を 2 枚目とする。
        _screenGap = screens.Length > 1 ? screens[1].X - first.X - _work.Width : 0;
        foreach (var window in scene.Windows)
        {
            var element = new Border { Style = _windowStyle };
            if (window.Focus)
            {
                element.Child = new Border { Style = _focusStyle, Margin = new(2) };
            }

            _windows.Add((element, window));
            _canvas.Children.Add(element);
        }

        if (scene.Pin)
        {
            _pin = new() { Style = _pinStyle, Width = PinSize, Height = PinSize };
            _canvas.Children.Add(_pin);
        }
    }

    private void Add(FrameworkElement element, Rect bounds)
    {
        element.Width = bounds.Width;
        element.Height = bounds.Height;
        Canvas.SetLeft(element, bounds.X);
        Canvas.SetTop(element, bounds.Y);
        _canvas.Children.Add(element);
    }

    private void Place(double progress)
    {
        foreach (var (element, window) in _windows)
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
}
