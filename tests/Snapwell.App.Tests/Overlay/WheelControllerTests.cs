using Snapwell.App.Dragging;
using Snapwell.App.Hotkeys;
using Snapwell.App.Lifecycle;
using Snapwell.App.Overlay;
using Snapwell.App.Tests.Motion;
using Snapwell.Core.Commands;
using Snapwell.Core.Geometry;
using Snapwell.Core.Layout;
using Snapwell.Core.Overlay;
using Snapwell.Core.Settings;
using Snapwell.Core.Snapping;
using Snapwell.Core.Wheel;
using Snapwell.Platform.Hooks;
using Snapwell.Platform.Monitors;

namespace Snapwell.App.Tests.Overlay;

/// <summary>ホイールの開閉・選択・実行と、ランチャーや常駐本体との接続を検証する。</summary>
public sealed class WheelControllerTests
{
    private static readonly PixelRect _window = new(100, 100, 400, 300);

    [Fact]
    public void HotkeyOpensAndClosesTheWheelAndRestoresBindings()
    {
        using var fixture = new Fixture();
        fixture.Wheel.Open();

        Assert.True(fixture.Wheel.IsOpen);
        Assert.True(fixture.Capture);
        Assert.Contains(fixture.Applied, binding => binding.Id == (int)WheelInput.Cancel);
        Assert.Equal(fixture.Center, fixture.Presenter.Scene!.Center);

        Assert.True(fixture.Wheel.Handle(new((int)WindowCommand.OpenWheel)));
        fixture.AssertClosed();
    }

    [Fact]
    public void ExcludedWindowDoesNotOpenTheWheel()
    {
        using var fixture = new Fixture();
        fixture.Inspector.Window = fixture.Inspector.Window with { ProcessId = 999 };
        fixture.Wheel.Open();

        Assert.False(fixture.Wheel.IsOpen);
        Assert.False(fixture.Capture);
        Assert.Null(fixture.Presenter.Scene);
    }

    [Theory]
    [InlineData(180, 1, WheelSplitRatio.TwoThirds)]
    [InlineData(180, -1, WheelSplitRatio.OneThird)]
    [InlineData(0, 1, WheelSplitRatio.TwoThirds)]
    [InlineData(90, -1, WheelSplitRatio.OneThird)]
    [InlineData(-90, 0, WheelSplitRatio.OneHalf)]
    public void WheelChangesTheHalfRatioAndCommitsThePreviewedBounds(double degrees, int direction,
        WheelSplitRatio ratio)
    {
        using var fixture = new Fixture();
        fixture.Wheel.Open();
        fixture.Move(degrees, 60);
        if (direction != 0)
        {
            fixture.Wheel.HandleWheel(new(120 * direction, 0, 0, 0));
        }

        Assert.Equal(ratio, fixture.Wheel.Ratio);
        var part = WheelLayout.Fractions(fixture.Wheel.Hover, ratio)!.Value;
        var expected = CommandPlanner.PlanFraction(_window, true, fixture.Areas,
            MonitorGridResolver.Plan(fixture.Options, "main"), MonitorGridResolver.Spacing(fixture.Options, "main"),
            part.X0, part.X1, part.Y0, part.Y1)!.Value;
        Assert.Equal(expected, fixture.Preview.Current);

        fixture.Click(degrees, 60);

        Assert.Equal((1, expected), fixture.Placed.Select(item => (item.Handle, item.Target)).Single());
        fixture.AssertClosed();
    }

    [Fact]
    public void HighResolutionWheelDeltasAccumulateToOneStep()
    {
        using var fixture = new Fixture();
        fixture.Wheel.Open();
        fixture.Move(180, 60);
        for (var i = 0; i < 3; i++)
        {
            fixture.Wheel.HandleWheel(new(30, 0, 0, 0));
        }

        Assert.Equal(WheelSplitRatio.OneHalf, fixture.Wheel.Ratio);
        fixture.Wheel.HandleWheel(new(30, 0, 0, 0));
        Assert.Equal(WheelSplitRatio.TwoThirds, fixture.Wheel.Ratio);
    }

    [Theory]
    [InlineData(-90, WindowCommand.Maximize)]
    [InlineData(90, WindowCommand.CenterWindow)]
    [InlineData(0, WindowCommand.NextMonitor)]
    public void OuterRingPlacementsMatchTheHotkeyPlan(double degrees, WindowCommand command)
    {
        using var fixture = new Fixture(new TwoMonitors());
        fixture.Wheel.Open();
        fixture.Move(degrees, 125);
        var expected = MonitorGridResolver.PlanCommand(fixture.Options, command, _window, true, fixture.Areas)!.Value;

        Assert.Equal(expected, fixture.Preview.Current);
        fixture.Click(degrees, 125);

        Assert.Equal(expected, Assert.Single(fixture.Placed).Target);
        fixture.AssertClosed();
    }

    [Theory]
    [InlineData(-45, 1)]
    [InlineData(45, -1)]
    public void GrowAndShrinkResizeUniformly(double degrees, int step)
    {
        using var fixture = new Fixture();
        fixture.Wheel.Open();
        var expected = CommandPlanner.PlanUniformResize(_window, true, fixture.Areas,
            MonitorGridResolver.Plan(fixture.Options, "main"), MonitorGridResolver.Spacing(fixture.Options, "main"),
            step)!.Value;
        fixture.Click(degrees, 125);

        Assert.Equal(expected, Assert.Single(fixture.Placed).Target);
    }

    [Fact]
    public void ThirdsSubmenuOpensFromItsParentAndPlacesTheChosenThird()
    {
        using var fixture = new Fixture();
        fixture.Wheel.Open();
        fixture.Click(180, 125);
        Assert.True(fixture.Wheel.IsOpen);
        Assert.Equal(WheelSubmenu.Thirds, fixture.Presenter.Scene!.Submenu);

        fixture.Move(150, 180);
        var expected = fixture.Preview.Current!.Value;
        fixture.Click(150, 180);

        Assert.True(expected.X > 1200);
        Assert.Equal(expected, Assert.Single(fixture.Placed).Target);
    }

    [Fact]
    public void DisplayLayoutsSubmenuRunsTheArrangement()
    {
        using var fixture = new Fixture();
        fixture.Wheel.Open();
        fixture.Move(-135, 125);
        fixture.Click(-150, 180);

        Assert.Equal([WindowCommand.ArrangeRows], fixture.Ran);
        Assert.Empty(fixture.Placed);
        fixture.AssertClosed();
    }

    [Fact]
    public void ArrowAndCycleKeysSelectBeforeAcceptConfirms()
    {
        using var fixture = new Fixture();
        fixture.Wheel.Open();
        fixture.Key(WheelInput.Left);
        fixture.Key(WheelInput.Up);
        Assert.Equal(WheelAction.TopLeftQuarter, fixture.Wheel.Hover);
        fixture.Key(WheelInput.Thirds);
        Assert.Equal(WheelAction.LeftThird, fixture.Wheel.Hover);
        fixture.Key(WheelInput.Thirds);
        Assert.Equal(WheelAction.CenterThird, fixture.Wheel.Hover);
        foreach (var expected in new[] { WheelAction.ArrangeColumns, WheelAction.ArrangeRows,
            WheelAction.ArrangeGrid, WheelAction.ArrangeMainAndStack, WheelAction.ArrangeColumns })
        {
            fixture.Key(WheelInput.Layouts);
            Assert.Equal(expected, fixture.Wheel.Hover);
        }

        fixture.Key(WheelInput.Accept);

        Assert.Equal([WindowCommand.ArrangeColumns], fixture.Ran);
        fixture.AssertClosed();
    }

    [Theory]
    [InlineData("escape")]
    [InlineData("overlay-right")]
    [InlineData("global-right")]
    [InlineData("global-outside")]
    [InlineData("hub")]
    [InlineData("target-gone")]
    [InlineData("disabled")]
    [InlineData("foreground")]
    [InlineData("fault")]
    [InlineData("dispose")]
    public void EveryCancellationReleasesCaptureAndBindings(string path)
    {
        using var fixture = new Fixture();
        fixture.Wheel.Open();
        switch (path)
        {
            case "escape":
                fixture.Key(WheelInput.Cancel);
                break;
            case "overlay-right":
                fixture.Presenter.Raise(new(OverlayPointerKind.RightDown, fixture.Center));
                break;
            case "global-right":
                fixture.Wheel.HandleGlobalPointer(new(MouseButtonKind.Right, true, 0, 0, 0));
                break;
            case "global-outside":
                fixture.Wheel.HandleGlobalPointer(new(MouseButtonKind.Left, true, 5, 5, 0));
                break;
            case "hub":
                fixture.Click(0, 0);
                break;
            case "target-gone":
                fixture.Inspector.Exists = false;
                fixture.Wheel.ValidateTarget();
                break;
            case "disabled":
                fixture.Wheel.SetEnabled(false);
                Assert.DoesNotContain(fixture.Applied, binding => binding.Id == (int)WindowCommand.OpenWheel);
                break;
            case "foreground":
                fixture.Wheel.HandleForegroundChanged(new(0));
                break;
            case "fault":
                fixture.Presenter.Fail();
                break;
            case "dispose":
                fixture.Wheel.Dispose();
                break;
        }

        Assert.False(fixture.Wheel.IsOpen);
        Assert.False(fixture.Capture);
        Assert.DoesNotContain(fixture.Applied, binding => WheelInputBindings.Contains(binding.Id));
        Assert.Null(fixture.Preview.Current);
        Assert.Null(fixture.Presenter.Scene);
        Assert.Empty(fixture.Placed);
    }

    [Fact]
    public void RestoreReturnsToTheBoundsBeforeConsecutiveSnaps()
    {
        using var fixture = new RuntimeFixture();
        fixture.Snap(WindowCommand.LeftHalf);
        fixture.Snap(WindowCommand.RightHalf);
        fixture.Runtime.Handle(new KeyChord((int)WindowCommand.OpenWheel));
        fixture.Runtime.Handle(new KeyChord((int)WheelInput.Restore));

        Assert.Equal(_window, fixture.Motion.Requests[^1].Target);
        Assert.False(fixture.History.TryPeek(1, out _));
        Assert.False(fixture.Capture);
    }

    [Fact]
    public void DragStartIsRememberedAndDestroyedWindowsAreForgotten()
    {
        using var fixture = new RuntimeFixture();
        fixture.Runtime.Handle(new MoveSizeStarted(1));

        Assert.True(fixture.History.TryPeek(1, out var entry));
        Assert.Equal(_window, entry.Bounds);

        fixture.Runtime.Handle(new WindowDestroyed(1));
        Assert.False(fixture.History.TryPeek(1, out _));
    }

    [Fact]
    public void LauncherAndWheelAreExclusiveAndMouseWheelIsRouted()
    {
        using var fixture = new RuntimeFixture();
        fixture.Runtime.Handle(new KeyChord((int)WindowCommand.OpenLauncher));
        Assert.True(fixture.Launcher.IsOpen);

        fixture.Runtime.Handle(new KeyChord((int)WindowCommand.OpenWheel));
        Assert.False(fixture.Launcher.IsOpen);
        Assert.True(fixture.Wheel.IsOpen);

        fixture.Runtime.Handle(new KeyChord((int)WheelInput.Left));
        fixture.Runtime.Handle(new MouseWheel(120, 0, 0, 0));
        Assert.Equal(WheelSplitRatio.TwoThirds, fixture.Wheel.Ratio);

        fixture.Runtime.Handle(new KeyChord((int)WindowCommand.OpenLauncher));
        Assert.False(fixture.Wheel.IsOpen);
        Assert.False(fixture.Capture);
        Assert.True(fixture.Launcher.IsOpen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PausingOrDisposingTheRuntimeReleasesCapture(bool dispose)
    {
        using var fixture = new RuntimeFixture();
        fixture.Runtime.Handle(new KeyChord((int)WindowCommand.OpenWheel));
        Assert.True(fixture.Capture);
        if (dispose)
        {
            fixture.Runtime.Dispose();
        }
        else
        {
            fixture.Runtime.SetEnabled(false);
        }

        Assert.False(fixture.Capture);
        Assert.False(fixture.Wheel.IsOpen);
        Assert.DoesNotContain(fixture.Applied, binding => WheelInputBindings.Contains(binding.Id));
    }

    [Fact]
    public void RasterizedWheelPaintsTheHoveredSectorAndKeepsTheHubHittable()
    {
        var scene = new WheelScene(new(0, 0, 1920, 1040), 1.5, new(960, 520), OverlayTheme.Light)
        {
            Hover = WheelAction.LeftHalf,
            Label = "Left half",
            Shortcut = "←",
            ShowRatio = true,
        };
        var frame = WheelArt.Rasterize(scene);
        var center = frame.Width / 2;
        byte Alpha(int dx, int dy) => frame.Pixels[((center + dy) * frame.Width + center + dx) * 4 + 3];

        // 中央は × と透ける面だけで、クリックは受け取る。円の外は背後へ通す。
        Assert.True(Alpha(0, 0) >= 1);
        Assert.Equal(0, Alpha(-center, -center));
        Assert.Equal(255, Alpha(-75, 25));
        Assert.Equal(255, Alpha(0, 255));
        Assert.Equal(WheelArt.Bounds(scene).Width, frame.Height);
    }

    [Theory]
    [InlineData("validate")]
    [InlineData("escape")]
    [InlineData("accept")]
    [InlineData("pointer")]
    [InlineData("wheel")]
    public void MonitorFailureClosesTheWheelAndReleasesCapture(string path)
    {
        var monitors = new SwitchableMonitors();
        using var fixture = new Fixture(monitors);
        fixture.Wheel.Open();
        fixture.Move(180, 60);
        monitors.Fail = true;

        var failure = Record.Exception(() =>
        {
            switch (path)
            {
                case "validate":
                    fixture.Wheel.ValidateTarget();
                    break;
                case "escape":
                    fixture.Key(WheelInput.Cancel);
                    break;
                case "accept":
                    fixture.Key(WheelInput.Accept);
                    break;
                case "pointer":
                    fixture.Move(0, 60);
                    break;
                case "wheel":
                    fixture.Wheel.HandleWheel(new(120, 0, 0, 0));
                    break;
            }
        });

        // 描画スレッドから呼ぶ経路は例外を返さず、ほかは配送側が記録できるように返す。
        Assert.Equal(path == "pointer", failure is null);
        fixture.AssertClosed();
        Assert.Empty(fixture.Placed);
    }

    [Theory]
    [InlineData(-2000, 100, 400, 300, 0, 100, 400, 300)]
    [InlineData(2200, 900, 400, 300, 1520, 740, 400, 300)]
    [InlineData(-2560, 0, 2560, 1400, 0, 0, 1920, 1040)]
    [InlineData(1700, 100, 400, 300, 1520, 100, 400, 300)]
    [InlineData(200, 200, 400, 300, 200, 200, 400, 300)]
    public void RestoreStaysInsideTheConnectedMonitors(int x, int y, int width, int height,
        int expectedX, int expectedY, int expectedWidth, int expectedHeight)
    {
        using var fixture = new Fixture();
        fixture.History.RecordBeforeMove(1, new(x, y, width, height), false);
        fixture.Wheel.Open();
        var expected = new PixelRect(expectedX, expectedY, expectedWidth, expectedHeight);
        fixture.Move(135, 125);
        Assert.Equal(expected, fixture.Preview.Current);

        fixture.Key(WheelInput.Restore);

        Assert.Equal(expected, Assert.Single(fixture.Placed).Target);
    }

    [Fact]
    public void RestoreRefitsWhenAMonitorDisappearsDuringTheEnumeration()
    {
        var monitors = new ShrinkingMonitors();
        using var fixture = new Fixture(monitors);
        fixture.History.RecordBeforeMove(1, new(-2000, 100, 400, 300), false);
        fixture.Wheel.Open();
        // 入力の検証と復元先の計算までは 2 台、移動先の作業領域を選ぶ時には 1 台。
        monitors.TwoMonitorReads = 2;

        fixture.Key(WheelInput.Restore);

        Assert.Equal(new PixelRect(0, 100, 400, 300), Assert.Single(fixture.Placed).Target);
    }

    private sealed class ShrinkingMonitors : IMonitorSource
    {
        internal int TwoMonitorReads = int.MaxValue;

        public IReadOnlyList<MonitorInfo> GetMonitors() => TwoMonitorReads-- > 0
            ? new TwoMonitors().GetMonitors()
            : new FakeMonitors().GetMonitors();
    }

    [Fact]
    public void HideDuringTheFallbackHandoverDoesNotShowTheWheelAgain()
    {
        var fallback = new HandoverFallback();
        using var session = new WheelSession(null!, _ => throw new InvalidOperationException("surface"),
            () => fallback);
        fallback.BeforeFirstRequest = () =>
        {
            var hide = new Thread(session.Hide);
            hide.Start();
            Assert.True(hide.Join(TimeSpan.FromSeconds(5)));
        };

        session.Show(new(new(0, 0, 1920, 1040), 1, new(960, 520), OverlayTheme.Light));

        Assert.True(SpinWait.SpinUntil(() => fallback.Hides >= 2, TimeSpan.FromSeconds(5)));
        Assert.False(fallback.Visible);
    }

    private sealed class HandoverFallback : IOverlayPresenter
    {
        private volatile bool _visible;
        private int _hides;
        internal Action? BeforeFirstRequest;
        internal bool Visible => _visible;
        internal int Hides => Volatile.Read(ref _hides);
        public event Action<OverlayPointer>? Pointer { add { } remove { } }

        // 引き継ぎの要求が状態を読んだ後、反映する前に閉じる状況を作る。
        public void Request(PixelRect bounds, Func<OverlayFrame> paint)
        {
            Interlocked.Exchange(ref BeforeFirstRequest, null)?.Invoke();
            _visible = true;
        }

        public void Hide()
        {
            _visible = false;
            Interlocked.Increment(ref _hides);
        }

        public void Dispose() { }
    }

    private sealed class SwitchableMonitors : IMonitorSource
    {
        internal bool Fail;

        public IReadOnlyList<MonitorInfo> GetMonitors() => Fail
            ? throw new InvalidOperationException("monitors")
            : new FakeMonitors().GetMonitors();
    }

    [Theory]
    [InlineData(WheelSubmenu.None, 180, 154, false)]
    [InlineData(WheelSubmenu.None, 180, 180, false)]
    [InlineData(WheelSubmenu.Thirds, 180, 154, true)]
    [InlineData(WheelSubmenu.Thirds, 165, 180, true)]
    [InlineData(WheelSubmenu.Thirds, 195, 180, true)]
    [InlineData(WheelSubmenu.Thirds, 0, 180, false)]
    [InlineData(WheelSubmenu.DisplayLayouts, -135, 154, true)]
    public void RasterizedWheelReceivesClicksWhereverTheSubmenuStaysOpen(WheelSubmenu submenu, double degrees,
        double radius, bool hittable)
    {
        var scene = new WheelScene(new(0, 0, 1920, 1040), 1.5, new(960, 520), OverlayTheme.Light)
        {
            Submenu = submenu,
        };
        var frame = WheelArt.Rasterize(scene);
        var x = (int)(frame.Width / 2 + radius * 1.5 * Math.Cos(degrees * Math.PI / 180));
        var y = (int)(frame.Height / 2 + radius * 1.5 * Math.Sin(degrees * Math.PI / 180));

        Assert.Equal(hittable, frame.Pixels[(y * frame.Width + x) * 4 + 3] > 0);
    }

    private sealed class Presenter : IWheelPresenter
    {
        public bool IsAvailable { get; private set; } = true;
        public event Action<OverlayPointer>? Pointer;
        public event Action? Faulted;
        internal WheelScene? Scene { get; private set; }
        public void Show(WheelScene scene) => Scene = scene;
        public void Hide() => Scene = null;
        internal void Raise(OverlayPointer pointer) => Pointer?.Invoke(pointer);

        internal void Fail()
        {
            IsAvailable = false;
            Faulted?.Invoke();
        }

        public void Dispose() { }
    }

    private sealed class Preview : IZonePreview
    {
        internal PixelRect? Current { get; private set; }
        public void Show(PixelRect target) => Current = target;
        public void Hide() => Current = null;
    }

    private sealed class TwoMonitors : IMonitorSource
    {
        public IReadOnlyList<MonitorInfo> GetMonitors() =>
        [
            new("main", new(0, 0, 1920, 1040), new(0, 0, 1920, 1040), 96, 96, true),
            new("left", new(-2560, 0, 2560, 1400), new(-2560, 0, 2560, 1400), 144, 144, false),
        ];
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly FakeInspector Inspector = new();
        internal readonly Presenter Presenter = new();
        internal readonly Preview Preview = new();
        internal readonly PortableSettings Options = new();
        internal readonly List<(nint Handle, PixelRect Target)> Placed = [];
        internal readonly List<WindowCommand> Ran = [];
        internal readonly Vec2 Center = new(960, 520);
        internal readonly WindowRestoreHistory History = new();
        internal readonly WheelController Wheel;
        internal MonitorArea[] Areas { get; }
        internal bool Capture;
        internal IReadOnlyList<HotkeyBinding> Applied = [];

        internal Fixture(IMonitorSource? monitors = null)
        {
            monitors ??= new FakeMonitors();
            Areas = monitors.GetMonitors().Select(monitor => monitor.ToMonitorArea()).ToArray();
            var bindings = HotkeyBindingsBuilder.Build(DefaultHotkeys.Create()).Bindings;
            Wheel = new(Inspector, monitors, () => Options, Presenter, Preview,
                new((handle, target, _) => Placed.Add((handle, target)),
                    (handle, target, _) => Placed.Add((handle, target)), (command, _) => Ran.Add(command)),
                History, value => Capture = value, value => Applied = value, bindings, 999, () => Center,
                () => OverlayTheme.Light);
        }

        private Vec2 At(double degrees, double radius) => new(
            Center.X + radius * Math.Cos(degrees * Math.PI / 180),
            Center.Y + radius * Math.Sin(degrees * Math.PI / 180));

        internal void Move(double degrees, double radius) =>
            Presenter.Raise(new(OverlayPointerKind.Move, At(degrees, radius)));

        internal void Click(double degrees, double radius)
        {
            Presenter.Raise(new(OverlayPointerKind.Down, At(degrees, radius)));
            Presenter.Raise(new(OverlayPointerKind.Up, At(degrees, radius)));
        }

        internal void Key(WheelInput input) => Assert.True(Wheel.Handle(new((int)input)));

        internal void AssertClosed()
        {
            Assert.False(Wheel.IsOpen);
            Assert.False(Capture);
            Assert.DoesNotContain(Applied, binding => WheelInputBindings.Contains(binding.Id));
            Assert.Contains(Applied, binding => binding.Id == (int)WindowCommand.OpenWheel);
            Assert.Null(Preview.Current);
            Assert.Null(Presenter.Scene);
        }

        public void Dispose() => Wheel.Dispose();
    }

    // 常駐本体の配送を通して、ホットキー・ランチャー・ホイールをつなぐ。
    private sealed class RuntimeFixture : IDisposable
    {
        internal readonly FakeInspector Inspector = new();
        internal readonly FakeMotion Motion = new();
        internal readonly WindowRestoreHistory History = new();
        internal readonly LauncherController Launcher;
        internal readonly WheelController Wheel;
        internal readonly ResidentRuntime Runtime;
        internal bool Capture;
        internal IReadOnlyList<HotkeyBinding> Applied = [];

        internal RuntimeFixture()
        {
            var monitors = new FakeMonitors();
            var options = new PortableSettings();
            var bindings = HotkeyBindingsBuilder.Build(DefaultHotkeys.Create()).Bindings;
            var drag = new DragSnapController(Inspector, monitors, Motion, () => options, _ => { }, 999);
            WheelController? wheel = null;
            var hotkeys = new HotkeyCommandExecutor(Inspector, monitors, Motion, null!, () => options, () => true,
                () => { }, 999, () =>
                {
                    wheel?.Close();
                    Launcher!.Open();
                }, openWheel: () => wheel?.Open(), history: History);
            Launcher = new(Inspector, monitors, () => options, new RecordingPresenter(), hotkeys.Place,
                value => Applied = value, bindings, 999);
            wheel = Wheel = new(Inspector, monitors, () => options, new Presenter(), new Preview(),
                new(hotkeys.Place, hotkeys.PlaceRestored, hotkeys.ExecuteForTarget), History,
                value => Capture = value, value => Applied = value, bindings, 999, () => new Vec2(960, 520),
                () => OverlayTheme.Light);
            Runtime = new(drag, hotkeys, Motion, bindings, value => Applied = value, Launcher, wheel: Wheel);
        }

        // 着地まで進めて、次の操作の現在位置を着地先にする。
        internal void Snap(WindowCommand command)
        {
            Runtime.Handle(new KeyChord((int)command));
            var target = Motion.Requests[^1].Target;
            Motion.FinishMoving(1);
            Inspector.Window = Inspector.Window with { VisualBounds = target, WindowBounds = target };
        }

        public void Dispose() => Runtime.Dispose();
    }
}
