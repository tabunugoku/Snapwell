using Snapwell.App.Dragging;
using Snapwell.App.Hotkeys;
using Snapwell.App.Lifecycle;
using Snapwell.App.Overlay;
using Snapwell.App.Tests.Motion;
using Snapwell.Core.Commands;
using Snapwell.Core.Geometry;
using Snapwell.Core.Overlay;
using Snapwell.Core.Settings;
using Snapwell.Core.Wheel;
using Snapwell.Platform.Hooks;

namespace Snapwell.App.Tests.Overlay;

public sealed class WheelHoldReleaseTests
{
    // FakeMonitors は 96 DPI の 1920×1040 なので、ホイールの論理の寸法がそのまま画素になる。
    private const int CenterX = 960;
    private const int CenterY = 520;

    [Fact]
    public void ReleasingOverASectorSnapsToTheRatioChosenWithTheMouseWheel()
    {
        using var fixture = new Fixture();
        fixture.Press();
        Assert.True(fixture.Wheel.IsOpen);
        Assert.True(fixture.Capture);
        Assert.True(fixture.Tracking);

        fixture.Move(CenterX - 60, CenterY);
        Assert.Equal(WheelAction.LeftHalf, fixture.Wheel.Hover);
        var half = fixture.Preview.Current!.Value;
        fixture.Runtime.Handle(new MouseWheel(120, CenterX - 60, CenterY, 2));
        var expected = fixture.Preview.Current!.Value;
        Assert.True(expected.Width > half.Width);

        fixture.Release(CenterX - 60, CenterY);

        Assert.Equal(expected, Assert.Single(fixture.Motion.Requests).Target);
        fixture.AssertClosed();
    }

    [Fact]
    public void TheReleasePositionDecidesEvenWithoutAMoveEvent()
    {
        using var fixture = new Fixture();
        fixture.Press();

        fixture.Release(CenterX + 60, CenterY);

        Assert.True(Assert.Single(fixture.Motion.Requests).Target.X >= CenterX);
        fixture.AssertClosed();
    }

    [Theory]
    [InlineData(CenterX, CenterY)]
    [InlineData(CenterX + 900, CenterY)]
    [InlineData(CenterX - 210, CenterY - 1)]
    public void ReleasingOnTheHubOrOutsideCancels(int x, int y)
    {
        using var fixture = new Fixture();
        fixture.Press();
        fixture.Move(CenterX - 60, CenterY);
        fixture.Move(x, y);

        fixture.Release(x, y);

        Assert.Empty(fixture.Motion.Requests);
        fixture.AssertClosed();
    }

    // 画面の端では中心を内側へ寄せるため、押した位置が扇形に重なる。
    [Fact]
    public void ReleasingWithoutMovingNearTheScreenEdgeDoesNotSnap()
    {
        using var fixture = new Fixture();
        fixture.Runtime.Handle(new WheelTrigger(true, 2, CenterY, 1, fixture.Generation));

        fixture.Release(3, CenterY);

        Assert.Empty(fixture.Motion.Requests);
        fixture.AssertClosed();
    }

    [Fact]
    public void EscapeCancelsAndTheLaterReleaseDoesNothing()
    {
        using var fixture = new Fixture();
        fixture.Press();
        fixture.Move(CenterX - 60, CenterY);
        var cancel = fixture.Applied.First(binding =>
            binding.Id == (int)WheelInput.Cancel && binding.Modifiers == KeyModifiers.Alt);

        fixture.Runtime.Handle(new KeyChord(cancel.Id));
        fixture.AssertClosed();
        fixture.Release(CenterX - 60, CenterY);

        Assert.Empty(fixture.Motion.Requests);
    }

    // 修飾キーを押したままでも、ホイールのキーがアプリや OS へ抜けない。
    [Theory]
    [InlineData(WheelMouseTrigger.Alt, KeyModifiers.Alt)]
    [InlineData(WheelMouseTrigger.CtrlAlt, KeyModifiers.Control | KeyModifiers.Alt)]
    [InlineData(WheelMouseTrigger.ShiftAlt, KeyModifiers.Shift | KeyModifiers.Alt)]
    public void WheelKeysWorkWhileTheTriggerModifiersAreHeld(WheelMouseTrigger trigger, KeyModifiers held)
    {
        using var fixture = new Fixture(trigger);
        fixture.Press();

        Assert.Contains(fixture.Applied, binding =>
            binding.Id == (int)WheelInput.Left && binding.Modifiers == held);
        Assert.Contains(fixture.Applied, binding =>
            binding.Id == (int)WheelInput.Left && binding.Modifiers == KeyModifiers.None);
        var matcher = new HotkeyMatcher();
        matcher.SetBindings(fixture.Applied);
        foreach (var key in new (KeyModifiers Modifier, uint VirtualKey)[]
            { (KeyModifiers.Control, 0x11), (KeyModifiers.Alt, 0x12), (KeyModifiers.Shift, 0x10) })
        {
            if ((held & key.Modifier) != 0)
            {
                matcher.ProcessKey(key.VirtualKey, true);
            }
        }

        Assert.Equal((int)WheelInput.Cancel, matcher.ProcessKey(0x1B, true).Id);
    }

    // Ctrl+Alt+Space は、Ctrl+Alt を押したままの「決定」より、ランチャーを開くキーを優先する。
    [Fact]
    public void HeldWheelKeysDoNotShadowTheLauncherHotkey()
    {
        using var fixture = new Fixture(WheelMouseTrigger.CtrlAlt);
        fixture.Press();
        var matcher = new HotkeyMatcher();
        matcher.SetBindings(fixture.Applied);
        matcher.ProcessKey(0x11, true);
        matcher.ProcessKey(0x12, true);

        Assert.Equal((int)WindowCommand.OpenLauncher, matcher.ProcessKey(0x20, true).Id);
    }

    [Fact]
    public void PressingTheTriggerClosesTheLauncher()
    {
        using var fixture = new Fixture();
        fixture.Runtime.Handle(new KeyChord((int)WindowCommand.OpenLauncher));
        Assert.True(fixture.Launcher.IsOpen);

        fixture.Press();

        Assert.False(fixture.Launcher.IsOpen);
        Assert.True(fixture.Wheel.IsOpen);
    }

    [Fact]
    public void PausingClearsTheTriggerAndResumingRestoresIt()
    {
        using var fixture = new Fixture(WheelMouseTrigger.CtrlAlt);
        fixture.Runtime.SetEnabled(true);
        Assert.Equal(KeyModifiers.Control | KeyModifiers.Alt, fixture.Trigger);
        fixture.Press();

        fixture.Runtime.SetEnabled(false);
        Assert.Equal(KeyModifiers.None, fixture.Trigger);
        fixture.AssertClosed();
        fixture.Press();
        Assert.False(fixture.Wheel.IsOpen);

        fixture.Runtime.SetEnabled(true);
        Assert.Equal(KeyModifiers.Control | KeyModifiers.Alt, fixture.Trigger);

        fixture.Runtime.Dispose();
        Assert.Equal(KeyModifiers.None, fixture.Trigger);
    }

    [Theory]
    [InlineData(WheelMouseTrigger.Off, KeyModifiers.None)]
    [InlineData(WheelMouseTrigger.Alt, KeyModifiers.Alt)]
    [InlineData(WheelMouseTrigger.CtrlAlt, KeyModifiers.Control | KeyModifiers.Alt)]
    [InlineData(WheelMouseTrigger.ShiftAlt, KeyModifiers.Shift | KeyModifiers.Alt)]
    public void TheSettingMapsToModifiers(WheelMouseTrigger trigger, KeyModifiers expected) =>
        Assert.Equal(expected, ResidentRuntime.TriggerModifiers(trigger));

    [Theory]
    [InlineData("foreground")]
    [InlineData("drag")]
    [InlineData("dispose")]
    public void EveryCloseRouteReleasesTracking(string route)
    {
        using var fixture = new Fixture();
        fixture.Press();

        switch (route)
        {
            case "foreground":
                fixture.Runtime.Handle(new ForegroundChanged(0));
                break;
            case "drag":
                fixture.Runtime.Handle(new MoveSizeStarted(1));
                break;
            case "dispose":
                fixture.Runtime.Dispose();
                break;
        }

        fixture.AssertClosed();
    }

    [Fact]
    public void WheelHoldAndDragShareMouseTrackingWithoutCuttingEachOther()
    {
        using var thread = new HookThread(new HotkeyMatcher());
        var service = new HookService(thread, new SilentLog());

        service.MouseTrackingEnabled = true;
        service.WheelHoldTrackingEnabled = true;
        service.WheelHoldTrackingEnabled = false;
        Assert.True(thread.MouseTrackingEnabled);
        service.WheelHoldTrackingEnabled = true;
        service.MouseTrackingEnabled = false;
        Assert.True(thread.MouseTrackingEnabled);
        service.WheelHoldTrackingEnabled = false;
        Assert.False(thread.MouseTrackingEnabled);

        service.WheelTriggerModifiers = KeyModifiers.Alt;
        Assert.Equal(KeyModifiers.Alt, thread.WheelTriggerModifiers);
    }

    [Fact]
    public void ACancelFromTheHookClosesTheHeldWheelWithoutSnapping()
    {
        using var fixture = new Fixture();
        fixture.Press();
        fixture.Move(CenterX - 60, CenterY);

        fixture.Runtime.Handle(new WheelTrigger(false, CenterX - 60, CenterY, 2, Cancelled: true));

        fixture.AssertClosed();
        Assert.Empty(fixture.Motion.Requests);
    }

    [Fact]
    public void ACancelDoesNotCloseAWheelOpenedByTheHotkey()
    {
        using var fixture = new Fixture();
        fixture.Runtime.Handle(new KeyChord((int)WindowCommand.OpenWheel));

        fixture.Runtime.Handle(new WheelTrigger(false, 0, 0, 2, Cancelled: true));

        Assert.True(fixture.Wheel.IsOpen);
    }

    // 設定の再読込の前に配送を待っていた押下は、新しい実行部で開かない。
    [Theory]
    [InlineData(WheelMouseTrigger.Off, 0)]
    [InlineData(WheelMouseTrigger.Alt, -1)]
    public void APressFromAnOutdatedSettingDoesNotOpenTheWheel(WheelMouseTrigger trigger, int age)
    {
        using var fixture = new Fixture(trigger);
        fixture.Runtime.SetEnabled(true);

        fixture.Runtime.Handle(new WheelTrigger(true, CenterX, CenterY, 1, fixture.Generation + age));

        Assert.False(fixture.Wheel.IsOpen);
        Assert.False(fixture.Capture);
    }

    private sealed class SilentLog : IAppLog
    {
        public void Error(Exception exception) { }
    }

    private sealed class Presenter : IWheelPresenter
    {
        public bool IsAvailable => true;
        public event Action<OverlayPointer>? Pointer { add { } remove { } }
        public event Action? Faulted { add { } remove { } }
        public void Show(WheelScene scene) { }
        public void Hide() { }
        public void Dispose() { }
    }

    private sealed class Preview : IZonePreview
    {
        internal PixelRect? Current { get; private set; }
        public void Show(PixelRect target) => Current = target;
        public void Hide() => Current = null;
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly FakeInspector Inspector = new();
        internal readonly FakeMotion Motion = new();
        internal readonly Preview Preview = new();
        internal readonly LauncherController Launcher;
        internal readonly WheelController Wheel;
        internal readonly ResidentRuntime Runtime;
        internal bool Capture;
        internal bool Tracking;
        internal KeyModifiers Trigger;
        internal long Generation = 7;
        internal IReadOnlyList<HotkeyBinding> Applied = [];

        internal Fixture(WheelMouseTrigger trigger = WheelMouseTrigger.Alt)
        {
            var monitors = new FakeMonitors();
            var options = new PortableSettings();
            var bindings = HotkeyBindingsBuilder.Build(DefaultHotkeys.Create()).Bindings;
            var drag = new DragSnapController(Inspector, monitors, Motion, () => options, _ => { }, 999);
            WheelController? wheel = null;
            var hotkeys = new HotkeyCommandExecutor(Inspector, monitors, Motion, null!, () => options, () => true,
                () => { }, 999, () => Launcher!.Open(), openWheel: () => wheel?.Open());
            Launcher = new(Inspector, monitors, () => options, new RecordingPresenter(), hotkeys.Place,
                value => Applied = value, bindings, 999);
            wheel = Wheel = new(Inspector, monitors, () => options, new Presenter(), Preview,
                new(hotkeys.Place, hotkeys.PlaceRestored, command => hotkeys.Handle(new((int)command))),
                new WindowRestoreHistory(), value => Capture = value, value => Applied = value, bindings, 999,
                () => new Vec2(CenterX, CenterY), () => OverlayTheme.Light,
                trackPointer: value => Tracking = value);
            Runtime = new(drag, hotkeys, Motion, bindings, value => Applied = value, Launcher, wheel: Wheel,
                setWheelTrigger: value => Trigger = value, wheelTrigger: ResidentRuntime.TriggerModifiers(trigger),
                wheelGeneration: () => Generation);
        }

        internal void Press() => Runtime.Handle(new WheelTrigger(true, CenterX, CenterY, 1, Generation));

        internal void Move(int x, int y) => Runtime.Handle(new MouseMoved(x, y, 2));

        internal void Release(int x, int y) => Runtime.Handle(new WheelTrigger(false, x, y, 3));

        internal void AssertClosed()
        {
            Assert.False(Wheel.IsOpen);
            Assert.False(Capture);
            Assert.False(Tracking);
            Assert.DoesNotContain(Applied, binding => WheelInputBindings.Contains(binding.Id));
            Assert.Null(Preview.Current);
        }

        public void Dispose() => Runtime.Dispose();
    }
}
