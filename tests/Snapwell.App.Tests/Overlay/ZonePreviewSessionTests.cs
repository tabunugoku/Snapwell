using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Snapwell.App.Overlay;
using Snapwell.App.Tests.Motion;
using Snapwell.Core.Geometry;
using Snapwell.Core.Overlay;
using Snapwell.Platform.Monitors;

namespace Snapwell.App.Tests.Overlay;

/// <summary>DirectComposition の経路と、既存のオーバーレイへの引き継ぎを、実際のウィンドウを作らずに検証する。</summary>
public sealed class ZonePreviewSessionTests
{
    private static readonly PixelRect _area = new(0, 0, 200, 120);
    private static readonly PixelRect _target = new(20, 10, 100, 80);

    /// <summary>表示を確定する前のすべての段階と、割り込みの組み合わせ。</summary>
    public static IEnumerable<object[]> Interruptions =>
        from step in new[] { "draw", "present", "place", "commit", "raise" }
        from interruption in new[] { "hide", "pause", "dispose" }
        select new object[] { step, interruption };

    /// <summary>正常なら描画内容だけを STA へ渡し、既存のオーバーレイを作らない。</summary>
    [Fact]
    public void HealthySurfaceReceivesSceneOnStaWithoutFallback()
    {
        var fixture = new Fixture(new FakeSurface());
        using var session = fixture.Session;
        session.Request(_area, Scene(_target));
        var surface = fixture.Surfaces[0];
        TestTimeouts.WaitUntil(() => surface.Shown.Count == 1);
        Assert.Equal(ZonePreviewScene.Create(_area, _target), surface.Shown.Single());
        Assert.Equal(ApartmentState.STA, surface.Apartment);
        session.Hide();
        TestTimeouts.WaitUntil(() => surface.Hides == 1);
        Assert.Empty(fixture.Fallbacks);
        Assert.Empty(fixture.Diagnostics);
    }

    /// <summary>作成・表示・起床通知のどれで失敗しても、同じ内容を既存のオーバーレイで描き、消去も届ける。</summary>
    [Theory]
    [InlineData("create")]
    [InlineData("show")]
    [InlineData("exit")]
    [InlineData("wake")]
    public void FaultReplaysCurrentPreviewOnFallback(string fault)
    {
        var fixture = new Fixture(new FakeSurface { Fault = fault });
        using var session = fixture.Session;
        session.Request(_area, Scene(new(0, 0, 40, 40)));
        if (fault == "wake")
        {
            TestTimeouts.WaitUntil(() => fixture.Surfaces[0].Shown.Count == 1);
            session.Request(_area, Scene(_target));
        }

        TestTimeouts.WaitUntil(() => fixture.Fallbacks.Count == 1 && fixture.Fallbacks.Single().Requests.Count == 1);
        var fallback = fixture.Fallbacks.Single();
        var request = fallback.Requests.Single();
        Assert.Equal(_area, request.Bounds);
        Assert.Equal(OverlayPainter.Preview(_area, fault == "wake" ? _target : new(0, 0, 40, 40)).Pixels,
            request.Paint().Pixels);
        TestTimeouts.WaitUntil(() => fixture.Surfaces[0].Disposed || fault == "create");
        Assert.Contains("dcomp-fallback", fixture.Diagnostics);

        // 壊れた環境で、表示のたびに作り直しを試みない。
        session.Request(_area, Scene(_target));
        Assert.Equal(2, fallback.Requests.Count);
        Assert.Equal(1, fixture.Created);
        session.Hide();
        Assert.Equal(1, fallback.Hides);
    }

    /// <summary>引き継いだ描画でも、テーマ・拡大率・線の設定・予測線を欠かさない。</summary>
    [Fact]
    public void FallbackPaintsEveryOptionOfScene()
    {
        var fixture = new Fixture(new FakeSurface { Fault = "show" });
        using var session = fixture.Session;
        session.Request(_area, () => ZonePreviewScene.Create(_area, _target, OverlayTheme.Dark, 1.5, false, true,
            new(5, 5), new(90, 70)));
        TestTimeouts.WaitUntil(() => fixture.Fallbacks.Count == 1 && fixture.Fallbacks.Single().Requests.Count == 1);
        Assert.Equal(OverlayPainter.Preview(_area, _target, OverlayTheme.Dark, 1.5, false, true, new(5, 5),
            new(90, 70)).Pixels, fixture.Fallbacks.Single().Requests.Single().Paint().Pixels);
    }

    /// <summary>描画の途中で閉じてから失敗したら、閉じたプレビューを出し直さない。</summary>
    [Fact]
    public void FaultAfterHideDoesNotRestorePreview()
    {
        using var release = new ManualResetEventSlim(false);
        var fixture = new Fixture(new FakeSurface { Fault = "show", BlockShow = release });
        using var session = fixture.Session;
        try
        {
            session.Request(_area, Scene(_target));
            Assert.True(fixture.Surfaces[0].Entered.Wait(TestTimeouts.Completion));
            session.Hide();
        }
        finally
        {
            release.Set();
        }

        TestTimeouts.WaitUntil(() => fixture.Fallbacks.Count == 1);
        // 通知の処理が終わるまで待つため、同じロックを取る呼び出しを挟む。
        session.Hide();
        Assert.Empty(fixture.Fallbacks.Single().Requests);
    }

    /// <summary>
    /// 表示のどの段階で遅れても、その間に閉じる・止める・終了するが割り込めば、古いウィンドウを画面に出さない。
    /// 止めた後に再開して出した新しい表示にも、遅れて終わった古い表示が重ならない。
    /// </summary>
    [Theory]
    [MemberData(nameof(Interruptions))]
    public void DelayedShowNeverRevealsAfterInterruption(string step, string interruption)
    {
        using var release = new ManualResetEventSlim(false);
        var fixture = new Fixture(new FakeSurface { BlockShow = release, BlockAt = step }, new FakeSurface());
        using var session = fixture.Session;
        var (stale, next) = (fixture.Surfaces[0], fixture.Surfaces[1]);
        try
        {
            session.Request(_area, Scene(_target));
            Assert.True(stale.Entered.Wait(TestTimeouts.Completion));
            switch (interruption)
            {
                case "hide":
                    session.Hide();
                    break;
                case "pause":
                    session.SetEnabled(false);
                    session.SetEnabled(true);
                    session.Request(_area, Scene(_target));
                    TestTimeouts.WaitUntil(() => next.Shown.Count == 1);
                    break;
                default:
                    session.Dispose();
                    break;
            }
        }
        finally
        {
            release.Set();
        }

        if (interruption == "hide")
        {
            // 位置を変えた後にやめるときの後始末と、消去の要求の両方が隠すので、最後の手順で待つ。
            TestTimeouts.WaitUntil(() => stale.Hides == (step == "place" ? 2 : 1));
        }
        else
        {
            TestTimeouts.WaitUntil(() => stale.Disposed);
        }

        Assert.Empty(stale.Shown);
        Assert.Equal(step, stale.Steps.Last(value => value != "hide"));
        Assert.Equal(interruption == "pause" ? 1 : 0, next.Shown.Count);
        Assert.Empty(fixture.Fallbacks);
    }

    /// <summary>描画資源を失ったら 1 回だけ描き直し、続けて失ったら既存のオーバーレイへ移る。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void RecoverableFaultIsRedrawnOnce(int losses)
    {
        var fixture = new Fixture(new FakeSurface { Losses = losses });
        using var session = fixture.Session;
        session.Request(_area, Scene(_target));
        TestTimeouts.WaitUntil(() => losses == 1 ? fixture.Surfaces[0].Shown.Count == 1 : fixture.Fallbacks.Count == 1);
        Assert.Equal(2, fixture.Surfaces[0].Steps.Count(step => step == "draw"));
        Assert.Equal(losses - 1, fixture.Fallbacks.Count);
    }

    /// <summary>描画資源を失っている間に閉じたら、描き直さない。</summary>
    [Fact]
    public void RecoverableFaultAfterHideIsNotRedrawn()
    {
        using var release = new ManualResetEventSlim(false);
        var fixture = new Fixture(new FakeSurface { Losses = 1, BlockShow = release });
        using var session = fixture.Session;
        var surface = fixture.Surfaces[0];
        try
        {
            session.Request(_area, Scene(_target));
            Assert.True(surface.Entered.Wait(TestTimeouts.Completion));
            session.Hide();
        }
        finally
        {
            release.Set();
        }

        TestTimeouts.WaitUntil(() => surface.Hides == 1);
        Assert.Equal(["draw", "hide"], surface.Steps);
        Assert.Empty(fixture.Fallbacks);
    }

    /// <summary>描画が遅れても途中の要求をためず、最後の区画だけを出す。</summary>
    [Fact]
    public void OnlyLatestRequestIsDrawnAfterSlowFrame()
    {
        using var release = new ManualResetEventSlim(false);
        var fixture = new Fixture(new FakeSurface { BlockShow = release });
        using var session = fixture.Session;
        var surface = fixture.Surfaces[0];
        try
        {
            session.Request(_area, Scene(new(0, 0, 10, 10)));
            Assert.True(surface.Entered.Wait(TestTimeouts.Completion));
            session.Request(_area, () => throw new InvalidOperationException());
            session.Hide();
            session.Request(_area, Scene(_target));
        }
        finally
        {
            release.Set();
        }

        TestTimeouts.WaitUntil(() => !surface.Shown.IsEmpty);
        Assert.Equal(_target, Assert.Single(surface.Shown).Target);
        Assert.Empty(fixture.Fallbacks);
    }

    /// <summary>作業領域に何も見えない区画では、寸法のない表示をせずに消す。</summary>
    [Fact]
    public void EmptySceneHidesSurface()
    {
        var fixture = new Fixture(new FakeSurface());
        using var session = fixture.Session;
        session.Request(_area, Scene(new(500, 500, 10, 10)));
        TestTimeouts.WaitUntil(() => fixture.Surfaces[0].Hides == 1);
        Assert.Empty(fixture.Surfaces[0].Shown);
        Assert.Empty(fixture.Fallbacks);
    }

    /// <summary>停止で片付けて要求を捨て、再開後の最初の要求まで作り直さない。</summary>
    [Fact]
    public void PauseReleasesSurfaceAndResumeRestartsLazily()
    {
        var fixture = new Fixture(new FakeSurface(), new FakeSurface());
        using var session = fixture.Session;
        session.Request(_area, Scene(_target));
        TestTimeouts.WaitUntil(() => fixture.Surfaces[0].Shown.Count == 1);
        session.SetEnabled(false);
        TestTimeouts.WaitUntil(() => fixture.Surfaces[0].Disposed);
        Assert.Equal(fixture.Surfaces[0].OwnerThread, fixture.Surfaces[0].DisposeThread);
        session.Request(_area, Scene(_target));
        session.Hide();
        session.SetEnabled(true);
        Assert.Equal(1, fixture.Created);
        session.Request(_area, Scene(_target));
        TestTimeouts.WaitUntil(() => fixture.Surfaces[1].Shown.Count == 1);
        Assert.Empty(fixture.Fallbacks);
        Assert.Empty(fixture.Diagnostics);
    }

    /// <summary>引き継ぎ中の停止では既存のオーバーレイも止め、再開後は DirectComposition からやり直す。</summary>
    [Fact]
    public void PauseReleasesFallbackAndResumeRetriesDirectComposition()
    {
        var fixture = new Fixture(new FakeSurface { Fault = "create" }, new FakeSurface());
        using var session = fixture.Session;
        session.Request(_area, Scene(_target));
        TestTimeouts.WaitUntil(() => fixture.Fallbacks.Count == 1);
        session.SetEnabled(false);
        Assert.Equal(1, fixture.Fallbacks.Single().Disposals);
        session.SetEnabled(true);
        session.Request(_area, Scene(_target));
        TestTimeouts.WaitUntil(() => fixture.Surfaces[1].Shown.Count == 1);
        Assert.Single(fixture.Fallbacks);
    }

    /// <summary>終了は何度呼んでも安全で、終了後の要求と再開で作り直さない。</summary>
    [Fact]
    public void DisposeIsIdempotentAndFinal()
    {
        var fixture = new Fixture(new FakeSurface());
        var session = fixture.Session;
        session.Request(_area, Scene(_target));
        TestTimeouts.WaitUntil(() => fixture.Surfaces[0].Shown.Count == 1);
        session.Dispose();
        session.Dispose();
        TestTimeouts.WaitUntil(() => fixture.Surfaces[0].Disposed);
        session.SetEnabled(true);
        session.Request(_area, Scene(_target));
        session.Hide();
        Assert.Equal(1, fixture.Created);
        Assert.Empty(fixture.Fallbacks);
    }

    /// <summary>描画が止まっていても停止を待ち続けず、遅れて届いた失敗で新しい表示を壊さない。</summary>
    [Fact]
    public void StuckSurfaceDoesNotBlockStopOrAffectNextGeneration()
    {
        using var release = new ManualResetEventSlim(false);
        var fixture = new Fixture(new FakeSurface { Fault = "show", BlockShow = release }, new FakeSurface());
        using var session = fixture.Session;
        try
        {
            session.Request(_area, Scene(_target));
            Assert.True(fixture.Surfaces[0].Entered.Wait(TestTimeouts.Completion));
            session.SetEnabled(false);
            Assert.False(fixture.Surfaces[0].Disposed);
            Assert.Contains("dcomp-stop-timeout", fixture.Diagnostics);
            session.SetEnabled(true);
            session.Request(_area, Scene(_target));
            TestTimeouts.WaitUntil(() => fixture.Surfaces[1].Shown.Count == 1);
        }
        finally
        {
            release.Set();
        }

        TestTimeouts.WaitUntil(() => fixture.Surfaces[0].Disposed);
        Assert.Empty(fixture.Fallbacks);
        Assert.False(fixture.Surfaces[1].Disposed);
    }

    /// <summary>窓口は対象モニターの作業領域と拡大率・設定を描画内容に渡し、テーマは描画の時点で読む。</summary>
    [Fact]
    public void ZonePreviewBuildsSceneLazilyForSelectedMonitor()
    {
        var presenter = new ScenePresenter();
        var reads = 0;
        var preview = new ZonePreview(presenter, new ScaledMonitor(), () => { reads++; return OverlayTheme.Dark; },
            () => new() { ShowZoneLines = false });
        var target = new PixelRect(-150, -50, 120, 90);
        preview.Show(target, new(-140, -40), new(-60, 20));
        Assert.Equal(0, reads);
        var (workArea, create) = Assert.Single(presenter.Requests);
        Assert.Equal(new PixelRect(-200, -100, 400, 300), workArea);
        Assert.Equal(ZonePreviewScene.Create(workArea, target, OverlayTheme.Dark, 1.5, false, true, new(-140, -40),
            new(-60, 20)), create());
        preview.Hide();
        Assert.Equal(1, presenter.Hides);
    }

    /// <summary>デバイスを作り直して復帰できる失敗と、別の経路へ移るべき失敗を分ける。</summary>
    [Theory]
    [InlineData(0x887A0005, true)] // DXGI_ERROR_DEVICE_REMOVED
    [InlineData(0x887A0006, true)] // DXGI_ERROR_DEVICE_HUNG
    [InlineData(0x887A0007, true)] // DXGI_ERROR_DEVICE_RESET
    [InlineData(0x887A0020, true)] // DXGI_ERROR_DRIVER_INTERNAL_ERROR
    [InlineData(0x8899000C, true)] // D2DERR_RECREATE_TARGET
    [InlineData(0x887A0001, false)] // DXGI_ERROR_INVALID_CALL
    [InlineData(0x80004005, false)] // E_FAIL
    [SupportedOSPlatform("windows10.0.22000")]
    public void DeviceLossIsClassifiedByResult(uint result, bool lost) => Assert.Equal(lost,
        DCompZonePreviewGraphics.IsDeviceLost(Marshal.GetExceptionForHR(unchecked((int)result))!));

    private static Func<ZonePreviewScene> Scene(PixelRect target) => () => ZonePreviewScene.Create(_area, target);

    private sealed class Fixture
    {
        private int _created;

        internal Fixture(params FakeSurface[] surfaces)
        {
            Surfaces = surfaces;
            Session = new(_ =>
            {
                var surface = surfaces[Interlocked.Increment(ref _created) - 1];
                return surface.Fault == "create" ? throw new InvalidOperationException() : surface;
            }, () =>
            {
                var fallback = new FakeFallback();
                Fallbacks.Enqueue(fallback);
                return fallback;
            }, (_, state, _) => Diagnostics.Enqueue(state));
        }

        internal FakeSurface[] Surfaces { get; }
        internal ZonePreviewSession Session { get; }
        internal ConcurrentQueue<FakeFallback> Fallbacks { get; } = new();
        internal ConcurrentQueue<string> Diagnostics { get; } = new();
        internal int Created => Volatile.Read(ref _created);
    }

    private sealed class FakeSurface : IZonePreviewSurface, IZonePreviewSteps
    {
        private readonly AutoResetEvent _wake = new(false);
        private int _hides;
        private int _lost;
        private ZonePreviewScene? _drawn;
        private volatile bool _disposed;
        internal string? Fault { get; init; }
        /// <summary>描画資源を失う失敗を、最初の何回の描画で起こすか。</summary>
        internal int Losses { get; init; }
        internal ManualResetEventSlim? BlockShow { get; init; }
        /// <summary><see cref="BlockShow"/> で待つ段階。</summary>
        internal string BlockAt { get; init; } = "draw";
        internal ConcurrentQueue<string> Steps { get; } = new();
        internal ManualResetEventSlim Entered { get; } = new(false);
        internal ConcurrentQueue<ZonePreviewScene> Shown { get; } = new();
        internal int Hides => Volatile.Read(ref _hides);
        internal bool Disposed => _disposed;
        internal ApartmentState Apartment { get; private set; }
        internal int OwnerThread { get; private set; }
        internal int DisposeThread { get; private set; }

        public void Show(ZonePreviewScene scene, Func<bool> isCurrent)
        {
            Apartment = Thread.CurrentThread.GetApartmentState();
            OwnerThread = Environment.CurrentManagedThreadId;
            ZonePreviewSequence.Show(this, scene, isCurrent);
        }

        public void Draw(ZonePreviewScene scene)
        {
            _drawn = scene;
            Step("draw");
            if (Fault == "show")
            {
                throw new InvalidOperationException();
            }

            if (_lost < Losses)
            {
                _lost++;
                throw new TimeoutException();
            }
        }

        public void Present() => Step("present");

        public void Place(PixelRect bounds) => Step("place");

        public void Commit() => Step("commit");

        public void Raise() => Step("raise");

        public void Reveal()
        {
            Step("reveal");
            Shown.Enqueue(_drawn!);
        }

        public bool TryRecover(Exception exception) => exception is TimeoutException;

        public void Hide()
        {
            Steps.Enqueue("hide");
            Interlocked.Increment(ref _hides);
        }

        public void Run(Func<bool> process)
        {
            // "exit" は、停止の要求なしにループが戻る失敗。
            while (Fault != "exit" && process())
            {
                _wake.WaitOne();
            }
        }

        public void Wake()
        {
            // 最初の要求の起床通知は、作成の前後どちらに届くかが決まらないので、表示の後だけ失敗させる。
            if (Fault == "wake" && !Shown.IsEmpty)
            {
                _wake.Set();
                throw new InvalidOperationException();
            }

            _wake.Set();
        }

        public void Dispose()
        {
            DisposeThread = Environment.CurrentManagedThreadId;
            _disposed = true;
        }

        private void Step(string name)
        {
            Steps.Enqueue(name);
            if (name == BlockAt)
            {
                Entered.Set();
                BlockShow?.Wait();
            }
        }
    }

    private sealed class FakeFallback : IOverlayPresenter
    {
        private int _hides;
        internal ConcurrentQueue<(PixelRect Bounds, Func<OverlayFrame> Paint)> Requests { get; } = new();
        internal int Hides => Volatile.Read(ref _hides);
        internal int Disposals { get; private set; }
        public event Action<OverlayPointer>? Pointer { add { } remove { } }
        public void Request(PixelRect bounds, Func<OverlayFrame> paint) => Requests.Enqueue((bounds, paint));
        public void Hide() => Interlocked.Increment(ref _hides);
        public void Dispose() => Disposals++;
    }

    private sealed class ScenePresenter : IZonePreviewPresenter
    {
        internal List<(PixelRect WorkArea, Func<ZonePreviewScene> Create)> Requests { get; } = [];
        internal int Hides { get; private set; }
        public void Request(PixelRect workArea, Func<ZonePreviewScene> create) => Requests.Add((workArea, create));
        public void Hide() => Hides++;
        public void Dispose() { }
    }

    private sealed class ScaledMonitor : IMonitorSource
    {
        public IReadOnlyList<MonitorInfo> GetMonitors() =>
            [new("left", new(-200, -100, 400, 300), new(-200, -100, 400, 300), 144, 144, true)];
    }
}
