using Snapwell.App.Hotkeys;
using Snapwell.App.Overlay;
using Snapwell.App.Tests.Motion;
using Snapwell.Core.Commands;
using Snapwell.Core.Geometry;
using Snapwell.Core.Layout;
using Snapwell.Core.Localization;
using Snapwell.Core.Overlay;
using Snapwell.Core.Settings;
using Snapwell.Core.Wheel;
using Snapwell.Platform.Monitors;
using Snapwell.Platform.Windows;

namespace Snapwell.App.Tests.Overlay;

/// <summary>割り当てを変えたホイールの表示・実行と、追加した操作を検証する。</summary>
public sealed class WheelCustomSlotsTests
{
    private static readonly PixelRect _window = new(100, 100, 400, 300);

    [Fact]
    public void CustomSlotsReachThePresenterAndSelectTheAssignedAction()
    {
        using var fixture = new Fixture(WheelAction.LeftTwoThirds);
        fixture.Wheel.Open();
        fixture.Move(-90, 125);

        Assert.Equal(WheelAction.LeftTwoThirds, fixture.Wheel.Hover);
        Assert.Equal(WheelAction.LeftTwoThirds, fixture.Presenter.Scene!.OuterSlots[0]);
        Assert.Equal(UiText.Current.Get("Wheel.Action.LeftTwoThirds"), fixture.Presenter.Scene.Label);
    }

    [Theory]
    [InlineData(WheelAction.LeftTwoThirds, 0.0, 2.0 / 3)]
    [InlineData(WheelAction.RightTwoThirds, 1.0 / 3, 1.0)]
    public void TwoThirdsPreviewAndPlaceTheSameBounds(WheelAction action, double from, double to)
    {
        using var fixture = new Fixture(action);
        fixture.Wheel.Open();
        fixture.Move(-90, 125);
        var expected = CommandPlanner.PlanFraction(_window, true,
            new FakeMonitors().GetMonitors().Select(monitor => monitor.ToMonitorArea()).ToArray(),
            MonitorGridResolver.Plan(fixture.Options, "main"), MonitorGridResolver.Spacing(fixture.Options, "main"),
            from, to, 0, 1)!.Value;

        Assert.Equal(expected, fixture.Preview.Current);
        fixture.Click(-90, 125);

        Assert.Equal(expected, Assert.Single(fixture.Placed));
        Assert.False(fixture.Wheel.IsOpen);
    }

    [Theory]
    [InlineData(WheelAction.SnapAdjacentLeft, WindowCommand.SnapAdjacentLeft)]
    [InlineData(WheelAction.SnapAdjacentRight, WindowCommand.SnapAdjacentRight)]
    [InlineData(WheelAction.SnapAdjacentUp, WindowCommand.SnapAdjacentUp)]
    [InlineData(WheelAction.SnapAdjacentDown, WindowCommand.SnapAdjacentDown)]
    [InlineData(WheelAction.PreviousMonitor, WindowCommand.PreviousMonitor)]
    [InlineData(WheelAction.ArrangeAllMonitors, WindowCommand.ArrangeAllMonitors)]
    [InlineData(WheelAction.CenterKeepSize, WindowCommand.CenterWindowKeepSize)]
    [InlineData(WheelAction.OpenLauncher, WindowCommand.OpenLauncher)]
    public void CommandActionsCloseTheWheelAndRunTheHotkeyCommand(WheelAction action, WindowCommand command)
    {
        using var fixture = new Fixture(action);
        fixture.Wheel.Open();
        fixture.Click(-90, 125);

        Assert.Equal([command], fixture.Ran);
        Assert.Empty(fixture.Placed);
        Assert.False(fixture.Wheel.IsOpen);
        Assert.False(fixture.Capture);
    }

    [Theory]
    [InlineData(WheelAction.SnapAdjacentLeft)]
    [InlineData(WheelAction.PreviousMonitor)]
    [InlineData(WheelAction.CenterKeepSize)]
    [InlineData(WheelAction.OpenLauncher)]
    public void CommandActionsStayOnTheWindowThatOpenedTheWheel(WheelAction action)
    {
        var inspector = new FakeInspector();
        var first = inspector.Window;
        inspector.InspectResult = handle => handle is 1 or 2 ? first with { Handle = handle } : null;
        var motion = new FakeMotion();
        var launched = new List<nint>();
        var options = new PortableSettings();
        var monitors = new TwoMonitors();
        var executor = new HotkeyCommandExecutor(inspector, monitors, motion, new RecordingPosition(),
            () => options, () => true, () => { }, 999, openLauncherFor: launched.Add);
        using var fixture = new Fixture(action, run: executor.ExecuteForTarget, inspector: inspector,
            monitors: monitors);
        fixture.Wheel.Open();
        fixture.Move(-90, 125);

        // 前面の切り替えの通知が届く前に確定した場合。
        inspector.Foreground = 2;
        fixture.Click(-90, 125);

        nint moved = action == WheelAction.OpenLauncher
            ? Assert.Single(launched)
            : Assert.Single(motion.Requests).Handle;
        Assert.Equal(1, moved);
    }

    [Fact]
    public void AdjacentSnapShowsThePreviewFromTheExecutionSide()
    {
        using var fixture = new Fixture(WheelAction.SnapAdjacentLeft);
        fixture.Wheel.Open();
        fixture.Move(-90, 125);

        Assert.Equal(Fixture.AdjacentTarget, fixture.Preview.Current);
    }

    [Theory]
    [InlineData(WheelAction.ToggleTopMost)]
    [InlineData(WheelAction.Minimize)]
    [InlineData(WheelAction.CloseWindow)]
    public void WindowActionsCallThePositionApiWithoutAPreview(WheelAction action)
    {
        var api = new RecordingPosition();
        var inspector = new FakeInspector();
        var options = new PortableSettings();
        var executor = new HotkeyCommandExecutor(inspector, new FakeMonitors(), new FakeMotion(), api,
            () => options, () => true, () => { }, 999);
        using var fixture = new Fixture(action, executor.RunWindowAction);
        fixture.Wheel.Open();
        fixture.Move(-90, 125);
        Assert.Null(fixture.Preview.Current);

        fixture.Click(-90, 125);

        Assert.True(SpinWait.SpinUntil(() => api.Calls.Count == 1, TimeSpan.FromSeconds(5)));
        Assert.Equal((action, (nint)1), api.Calls.Single());
        Assert.False(fixture.Wheel.IsOpen);
    }

    [Theory]
    [InlineData("click")]
    [InlineData("accept")]
    [InlineData("release")]
    public void ConfirmingAnEmptySlotCancelsWithoutDoingAnything(string path)
    {
        using var fixture = new Fixture(WheelAction.None);
        if (path == "release")
        {
            fixture.Wheel.OpenFromHold(fixture.Center, default);
        }
        else
        {
            fixture.Wheel.Open();
        }

        fixture.Move(-90, 125);
        Assert.Equal(WheelAction.None, fixture.Wheel.Hover);
        Assert.Equal(UiText.Current.Get("Wheel.Action.Empty"), fixture.Presenter.Scene!.Label);
        switch (path)
        {
            case "click":
                fixture.Click(-90, 125);
                break;
            case "accept":
                fixture.Key(WheelInput.Accept);
                break;
            default:
                fixture.Wheel.HandleTriggerRelease(new(fixture.Center.X, fixture.Center.Y - 125));
                break;
        }

        Assert.False(fixture.Wheel.IsOpen);
        Assert.Empty(fixture.Ran);
        Assert.Empty(fixture.Placed);
    }

    [Fact]
    public void LetterKeysOnlyWorkForAssignedActions()
    {
        using var fixture = new Fixture(WheelAction.Minimize);
        fixture.Wheel.Open();

        // 最大化は既定の上 (12 時) から外したので、F は何もしない。
        fixture.Key(WheelInput.Fill);
        Assert.True(fixture.Wheel.IsOpen);
        Assert.Empty(fixture.Placed);

        fixture.Key(WheelInput.Center);
        Assert.False(fixture.Wheel.IsOpen);
        Assert.Single(fixture.Placed);
    }

    [Fact]
    public void ThirdsKeyCyclesDirectlyAssignedThirdsWithoutTheSubmenu()
    {
        using var fixture = new Fixture(WheelAction.RightThird);
        fixture.Options.WheelOuterSlots[6] = WheelAction.LeftThird;
        fixture.Wheel.Open();

        foreach (var expected in new[] { WheelAction.LeftThird, WheelAction.RightThird, WheelAction.LeftThird })
        {
            fixture.Key(WheelInput.Thirds);
            Assert.Equal(expected, fixture.Wheel.Hover);
            Assert.Equal(WheelSubmenu.None, fixture.Presenter.Scene!.Submenu);
        }
    }

    [Fact]
    public void RasterizedWheelDimsEmptySlotsAndKeepsThemHittable()
    {
        var outer = Enumerable.Repeat(WheelAction.None, WheelLayout.SlotCount).ToArray();
        var scene = new WheelScene(new(0, 0, 1920, 1040), 1, new(960, 520), OverlayTheme.Light)
        {
            OuterSlots = outer,
        };
        var frame = WheelArt.Rasterize(scene);
        var alpha = frame.Pixels[((frame.Height / 2 - 125) * frame.Width + frame.Width / 2) * 4 + 3];

        Assert.InRange(alpha, 1, 200);
        Assert.DoesNotContain(WheelArt.Pieces(scene), piece => piece.Hovered);
    }

    [Fact]
    public void HoveredPetalPopsOutwardByTheSpringProgress()
    {
        var scene = new WheelScene(new(0, 0, 1920, 1040), 1, new(960, 520), OverlayTheme.Light)
        {
            Hover = WheelAction.Fill,
        };
        double Outer(double progress) => WheelArt.Pieces(scene with { HoverPopProgress = progress })
            .Single(piece => piece.Action == WheelAction.Fill).OuterRadius;

        Assert.Equal(WheelLayout.OuterEnd, Outer(0));
        Assert.Equal(WheelLayout.OuterEnd + 3.5, Outer(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReducedMotionPopsImmediately(bool reduce)
    {
        var animator = new WheelAnimator();
        var scene = new WheelScene(new(0, 0, 1920, 1040), 1, new(960, 520), OverlayTheme.Light);
        animator.Update(scene, reduce);
        animator.Update(scene with { Hover = WheelAction.Fill }, reduce);

        Assert.Equal(reduce ? 1 : 0, animator.Apply(scene).HoverPopProgress);
    }

    [Theory]
    [InlineData(WheelAction.Thirds)]
    [InlineData(WheelAction.DisplayLayouts)]
    public void EveryAssignableActionHasAnIconAndSubmenuParentsStayHighlighted(WheelAction parent)
    {
        Assert.All(WheelLayout.AssignableActions.Where(action => action != WheelAction.None),
            action => Assert.NotEmpty(WheelArt.Icon(action)));
        var scene = new WheelScene(new(0, 0, 1920, 1040), 1, new(960, 520), OverlayTheme.Light)
        {
            Submenu = parent == WheelAction.Thirds ? WheelSubmenu.Thirds : WheelSubmenu.DisplayLayouts,
        };

        Assert.Equal(parent, Assert.Single(WheelArt.Pieces(scene), piece => piece.Hovered).Action);
    }

    private sealed class Presenter : IWheelPresenter
    {
        public bool IsAvailable => true;
        public event Action<OverlayPointer>? Pointer;
        public event Action? Faulted { add { } remove { } }
        internal WheelScene? Scene { get; private set; }
        public void Show(WheelScene scene) => Scene = scene;
        public void Hide() => Scene = null;
        internal void Raise(OverlayPointer pointer) => Pointer?.Invoke(pointer);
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
            new("side", new(1920, 0, 1920, 1040), new(1920, 0, 1920, 1040), 96, 96, false),
        ];
    }

    private sealed class RecordingPosition : IWindowPositionApi
    {
        internal System.Collections.Concurrent.ConcurrentQueue<(WheelAction, nint)> Calls { get; } = new();
        private bool Record(WheelAction action, nint handle)
        {
            Calls.Enqueue((action, handle));
            return true;
        }

        public bool Minimize(nint handle) => Record(WheelAction.Minimize, handle);
        public bool ToggleTopMost(nint handle) => Record(WheelAction.ToggleTopMost, handle);
        public bool CloseWindow(nint handle) => Record(WheelAction.CloseWindow, handle);
        public bool Restore(nint handle) => true;
        public bool SetBounds(nint handle, PixelRect bounds, bool positionOnly) => true;
        public bool SetBoundsAsync(nint handle, PixelRect bounds) => true;
        public bool ApplyBatch(IReadOnlyList<NativeWindowPlacement> placements, bool positionOnly) => true;
    }

    // 外リングの上 (12 時) だけを差し替えたホイール。
    private sealed class Fixture : IDisposable
    {
        internal static readonly PixelRect AdjacentTarget = new(0, 100, 400, 300);
        internal readonly PortableSettings Options = new();
        internal readonly Presenter Presenter = new();
        internal readonly Preview Preview = new();
        internal readonly List<PixelRect> Placed = [];
        internal readonly List<WindowCommand> Ran = [];
        internal readonly Vec2 Center = new(960, 520);
        internal readonly WheelController Wheel;
        internal bool Capture;

        internal Fixture(WheelAction top, Action<nint, WheelAction>? window = null,
            Action<WindowCommand, nint>? run = null, FakeInspector? inspector = null, IMonitorSource? monitors = null)
        {
            Options.WheelOuterSlots[0] = top;
            var bindings = HotkeyBindingsBuilder.Build(DefaultHotkeys.Create()).Bindings;
            run ??= (command, _) => Ran.Add(command);
            Wheel = new(inspector ?? new(), monitors ?? new FakeMonitors(), () => Options, Presenter, Preview,
                new((_, target, _) => Placed.Add(target), (_, target, _) => Placed.Add(target), run, window,
                    (_, _) => AdjacentTarget),
                new(), value => Capture = value, _ => { }, bindings, 999, () => Center, () => OverlayTheme.Light);
        }

        private Vec2 At(double degrees, double radius) => new(
            Center.X + radius * Math.Cos(degrees * Math.PI / 180),
            Center.Y + radius * Math.Sin(degrees * Math.PI / 180));

        internal void Move(double degrees, double radius)
        {
            Presenter.Raise(new(OverlayPointerKind.Move, At(degrees, radius)));
            Wheel.HandleGlobalMove(At(degrees, radius));
        }

        internal void Click(double degrees, double radius)
        {
            Presenter.Raise(new(OverlayPointerKind.Down, At(degrees, radius)));
            Presenter.Raise(new(OverlayPointerKind.Up, At(degrees, radius)));
        }

        internal void Key(WheelInput input) => Assert.True(Wheel.Handle(new((int)input)));

        public void Dispose() => Wheel.Dispose();
    }
}
