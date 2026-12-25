using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Snapwell.Core.Physics;
using Snapwell.Core.Setup;
using Windows.UI.ViewManagement;

namespace Snapwell.Settings.Controls;

/// <summary>Expander の中身の開閉を、固定の継続時間でなく臨界減衰のばねで動かす添付プロパティ。</summary>
public static class SpringExpander
{
    /// <summary>Enabled 添付プロパティ。SnapwellExpanderStyle が true にする。</summary>
    public static readonly DependencyProperty EnabledProperty =
        DependencyProperty.RegisterAttached(
            "Enabled",
            typeof(bool),
            typeof(SpringExpander),
            new PropertyMetadata(false, OnEnabledChanged));

    internal static readonly DependencyProperty AttachmentProperty =
        DependencyProperty.RegisterAttached(
            "Attachment",
            typeof(object),
            typeof(SpringExpander),
            new PropertyMetadata(null));

    // 添付の側からは設定セッションが見えないため、アプリの「動きを減らす」設定はウィンドウが読み方を渡す。
    internal static Func<bool> ReduceMotion { get; set; } = static () => false;

    /// <summary>Enabled 添付プロパティの値を取得する。</summary>
    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);

    /// <summary>Enabled 添付プロパティの値を設定する。</summary>
    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is Expander expander && (bool)args.NewValue && expander.GetValue(AttachmentProperty) is null)
        {
            expander.SetValue(AttachmentProperty, new Attachment(expander));
        }
    }

    /// <summary>一つの Expander に結びつく状態。中身の表示、角丸、移動をまとめて受け持つ。</summary>
    private sealed class Attachment
    {
        // 臨界減衰なので跳ね返らない。静止の判定は px と px/s。
        private const double Mass = 1;
        private const double Frequency = 5;
        private const double DampingRatio = 1;
        private const double RestDistance = 0.5;
        private const double RestSpeed = 20;

        private static readonly UISettings _systemSettings = new();

        private readonly Expander _expander;
        private readonly FrameLoop _loop;
        private Control? _header;
        private Border? _content;
        private CompositeTransform? _transform;
        private ScalarSpring? _spring;

        public Attachment(Expander expander)
        {
            _expander = expander;
            _loop = new(Step);
            expander.Loaded += (_, _) => Attach();
            expander.Unloaded += (_, _) => Snap();
            expander.Expanding += (_, _) => Move();
            expander.Collapsed += (_, _) => Move();
            expander.RegisterPropertyChangedCallback(Expander.ExpandDirectionProperty, (_, _) => Snap());
            if (expander.IsLoaded)
            {
                Attach();
            }
        }

        // 中身をすべて隠すときの移動量。下へ開くなら上、上へ開くなら下へ逃がす。
        private double HiddenOffset =>
            (_expander.ExpandDirection == ExpandDirection.Down ? -1 : 1) * _content!.ActualHeight;

        private void Attach()
        {
            _expander.ApplyTemplate();
            _header = FindChild(_expander, "ExpanderHeader") as Control;
            _content = FindChild(_expander, "ExpanderContent") as Border;
            _transform = _content?.RenderTransform as CompositeTransform;
            Snap();
        }

        // 移動せず、IsExpanded のとおりの最終状態にする。
        private void Snap()
        {
            _loop.Stop();
            if (_header is null || _content is null || _transform is null)
            {
                return;
            }

            ApplyCorners();
            _content.Visibility = _expander.IsExpanded ? Visibility.Visible : Visibility.Collapsed;
            _transform.TranslateY = 0;
        }

        private void Move()
        {
            var expanded = _expander.IsExpanded;
            var motion = SetupPresentation.IsMotionAllowed(_systemSettings.AnimationsEnabled, ReduceMotion());
            // 読み込み前は部品がないので何もせず、Loaded で最終状態にする。
            if (_header is null || _content is null || _transform is null || !_expander.IsLoaded || !motion ||
                (!expanded && _content.Visibility == Visibility.Collapsed))
            {
                Snap();
                return;
            }

            ApplyCorners();
            if (expanded)
            {
                _content.Visibility = Visibility.Visible;
                // 隠れていた中身は高さが 0 なので、移動量を得る前にレイアウトを済ませる。
                _expander.UpdateLayout();
            }

            // 動いている途中の反転は、位置と速度を引き継ぐ。
            if (!_loop.IsRunning || _spring is null)
            {
                _spring = new(Mass, Frequency, DampingRatio, RestDistance, RestSpeed, expanded ? HiddenOffset : 0);
            }

            _spring.Retarget(expanded ? 0 : HiddenOffset);
            _transform.TranslateY = _spring.Position;
            _loop.Start();
        }

        private bool Step(double seconds)
        {
            if (_spring!.Advance(seconds))
            {
                Snap();
                return false;
            }

            _transform!.TranslateY = _spring.Position;
            return true;
        }

        // 開いている間は、ヘッダーと中身が接する側の角を落とす。
        private void ApplyCorners()
        {
            var radius = _expander.CornerRadius;
            var top = new CornerRadius(radius.TopLeft, radius.TopRight, 0, 0);
            var bottom = new CornerRadius(0, 0, radius.BottomRight, radius.BottomLeft);
            var down = _expander.ExpandDirection == ExpandDirection.Down;
            _content!.CornerRadius = down ? bottom : top;
            _header!.CornerRadius = !_expander.IsExpanded ? radius : down ? top : bottom;
        }

        private static FrameworkElement? FindChild(DependencyObject parent, string name)
        {
            var count = VisualTreeHelper.GetChildrenCount(parent);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is FrameworkElement element && element.Name == name)
                {
                    return element;
                }

                if (FindChild(child, name) is { } found)
                {
                    return found;
                }
            }

            return null;
        }
    }
}

/// <summary>描画のたびに経過秒数を渡して呼び、false が返るか止められたら購読を解除する。</summary>
internal sealed class FrameLoop(Func<double, bool> step)
{
    private long _last;

    /// <summary>描画を購読しているか。</summary>
    public bool IsRunning { get; private set; }

    /// <summary>購読していなければ始める。</summary>
    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        IsRunning = true;
        _last = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRendering;
    }

    /// <summary>購読を解除する。</summary>
    public void Stop()
    {
        if (IsRunning)
        {
            IsRunning = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private void OnRendering(object? sender, object e)
    {
        // イベント引数は RenderingEventArgs へキャストしない。NativeAOT では InvalidCastException になるため、時間は自前で測る。
        var now = Stopwatch.GetTimestamp();
        var seconds = Stopwatch.GetElapsedTime(_last, now).TotalSeconds;
        _last = now;
        // 同じフレームの中で先に止められた場合は、呼ばない。
        if (IsRunning && !step(seconds))
        {
            Stop();
        }
    }
}
