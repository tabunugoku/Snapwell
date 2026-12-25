using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Snapwell.App.Hotkeys;
using Snapwell.App.Overlay;
using Snapwell.App.Tests.Motion;
using Snapwell.Core.Geometry;
using Snapwell.Core.Layout;
using Snapwell.Core.Overlay;
using Snapwell.Core.Settings;
using Snapwell.Platform.Hooks;
using Snapwell.Platform.Monitors;
using Snapwell.Platform.Windows;

namespace Snapwell.App.Tests.Overlay;

/// <summary>ランチャーの DirectComposition の経路と、既存のオーバーレイへの引き継ぎを、実際のウィンドウを作らずに検証する。</summary>
public sealed class LauncherSessionTests
{
    private static readonly PixelRect _area = new(0, 0, 200, 120);

    /// <summary>表示を確定する前のすべての段階と、割り込みの組み合わせ。</summary>
    public static IEnumerable<object[]> Interruptions =>
        from step in new[] { "draw", "present", "place", "commit", "raise" }
        from interruption in new[] { "hide", "pause", "dispose" }
        select new object[] { step, interruption };

    /// <summary>正常なら STA で描いて表示の成功を一度だけ通知し、既存のオーバーレイを作らない。</summary>
    [Fact]
    public void HealthySurfacePresentsOnStaWithoutFallback()
    {
        var fixture = new Fixture(new FakeSurface());
        using var session = fixture.Session;
        Assert.False(session.IsAvailable);
        session.Request(fixture.Request("a"));
        Assert.True(session.IsAvailable);
        TestTimeouts.WaitUntil(() => fixture.Presented.Count == 1);
        var surface = fixture.Surfaces[0];
        Assert.Equal(["draw", "present", "place", "commit", "raise", "reveal"], surface.Steps);
        Assert.Equal(ApartmentState.STA, surface.Apartment);
        session.Hide();
        TestTimeouts.WaitUntil(() => surface.Hides == 1);
        Assert.Equal(["a"], fixture.Presented);
        Assert.Empty(fixture.Fallbacks);
        Assert.Empty(fixture.Diagnostics);
    }

    /// <summary>押下と解放はその場で配送し、直前の移動を先に渡してドラッグの端点の順序を保つ。</summary>
    [Fact]
    public void PointerEventsKeepOrderAndCoalesceMoves()
    {
        var fixture = new Fixture(new FakeSurface());
        using var session = fixture.Session;
        var received = new ConcurrentQueue<OverlayPointer>();
        session.Pointer += received.Enqueue;
        session.Request(fixture.Request("a"));
        TestTimeouts.WaitUntil(() => fixture.Presented.Count == 1);
        var surface = fixture.Surfaces[0];
        surface.OnLoop(() =>
        {
            surface.Raise(new(OverlayPointerKind.Down, new(1, 1)));
            surface.Raise(new(OverlayPointerKind.Move, new(2, 2)));
            surface.Raise(new(OverlayPointerKind.Move, new(3, 3)));
            surface.Raise(new(OverlayPointerKind.Up, new(4, 4), true, 7));
        });
        TestTimeouts.WaitUntil(() => received.Count == 3);
        Assert.Equal([new(OverlayPointerKind.Down, new(1, 1)), new(OverlayPointerKind.Move, new(3, 3)),
            new(OverlayPointerKind.Up, new(4, 4), true, 7)], received);
        surface.OnLoop(() => surface.Raise(new(OverlayPointerKind.Move, new(5, 5))));
        TestTimeouts.WaitUntil(() => received.Count == 4);
        // 停止した後に古いウィンドウから届いた操作は渡さない。
        session.Dispose();
        surface.Raise(new(OverlayPointerKind.Down, new(6, 6)));
        Assert.Equal(4, received.Count);
    }

    /// <summary>描く間に届いた移動だけでは、描いた内容を捨てない。</summary>
    [Fact]
    public void PendingMoveDoesNotDiscardFrame()
    {
        using var release = new ManualResetEventSlim(false);
        var fixture = new Fixture(new FakeSurface { Block = release });
        using var session = fixture.Session;
        var surface = fixture.Surfaces[0];
        try
        {
            session.Request(fixture.Request("a"));
            Assert.True(surface.Entered.Wait(TestTimeouts.Completion));
            surface.Raise(new(OverlayPointerKind.Move, new(2, 2)));
        }
        finally
        {
            release.Set();
        }

        TestTimeouts.WaitUntil(() => fixture.Presented.Count == 1);
        Assert.Single(surface.Steps, step => step == "draw");
    }

    /// <summary>作成・表示・起床通知のどれで失敗しても、開いたまま同じ要求を既存の経路で描き、入力も消去も引き継ぐ。</summary>
    [Theory]
    [InlineData("create")]
    [InlineData("show")]
    [InlineData("exit")]
    [InlineData("wake")]
    public void FaultHandsOpenLauncherToFallback(string fault)
    {
        var fixture = new Fixture(new FakeSurface { Fault = fault });
        using var session = fixture.Session;
        var faults = 0;
        session.Faulted += () => faults++;
        var received = new ConcurrentQueue<OverlayPointer>();
        session.Pointer += received.Enqueue;
        session.Request(fixture.Request("a"));
        if (fault == "wake")
        {
            TestTimeouts.WaitUntil(() => fixture.Presented.Count == 1);
            session.Request(fixture.Request("b"));
        }

        TestTimeouts.WaitUntil(() => fixture.Fallbacks.Count == 1 && fixture.Fallbacks.Single().Requests.Count == 1);
        TestTimeouts.WaitUntil(() => fixture.Surfaces[0].Disposed || fault == "create");
        var fallback = fixture.Fallbacks.Single();
        Assert.True(session.IsAvailable);
        Assert.Equal(0, faults);
        Assert.Contains("launcher-dcomp-fallback", fixture.Diagnostics);
        var (bounds, paint, presented) = fallback.Requests.Single();
        Assert.Equal(_area, bounds);
        Assert.Equal(_area.Width, paint().Width);
        presented();
        Assert.Equal(fault == "wake" ? ["a", "b"] : ["a"], fixture.Presented);
        fallback.Raise(new(OverlayPointerKind.Down, new(1, 1)));
        Assert.Single(received);

        // 壊れた環境で、描画のたびに作り直しを試みない。
        session.Request(fixture.Request("c"));
        Assert.Equal(2, fallback.Requests.Count);
        Assert.Equal(1, fixture.Created);
        session.Hide();
        Assert.Equal(1, fallback.Hides);
    }

    /// <summary>失敗したスレッドの通知が届くまでの間も、開いているランチャーを閉じさせない。</summary>
    [Fact]
    public void LauncherStaysOpenAcrossHandover()
    {
        using var release = new ManualResetEventSlim(false);
        var fixture = new Fixture(new FakeSurface { Fault = "show", Block = release });
        using var session = fixture.Session;
        using var launcher = CreateLauncher(session);
        try
        {
            launcher.Open();
            Assert.True(fixture.Surfaces[0].Entered.Wait(TestTimeouts.Completion));
            launcher.ValidateTarget();
            Assert.True(launcher.IsOpen);
        }
        finally
        {
            release.Set();
        }

        TestTimeouts.WaitUntil(() => fixture.Fallbacks.Count == 1 && fixture.Fallbacks.Single().Requests.Count == 1);
        launcher.ValidateTarget();
        Assert.True(launcher.IsOpen);
        var fallback = fixture.Fallbacks.Single();
        var frame = fallback.Requests.Single().Paint();
        Assert.Equal((1920, 1040), (frame.Width, frame.Height));
        launcher.Handle(new((int)LauncherInput.Right));
        Assert.Equal(new ZoneCell(1, 0), launcher.Selection!.Cursor);
        Assert.Equal(2, fallback.Requests.Count);
        fallback.Raise(new(OverlayPointerKind.RightDown, new(10, 10)));
        Assert.False(launcher.IsOpen);
        Assert.Equal(1, fallback.Hides);
        LauncherPanelRenderer.ReleaseCurrent();
    }

    /// <summary>描画の途中で閉じてから失敗したら、閉じたランチャーを出し直さない。</summary>
    [Fact]
    public void FaultAfterHideDoesNotRestoreLauncher()
    {
        using var release = new ManualResetEventSlim(false);
        var fixture = new Fixture(new FakeSurface { Fault = "show", Block = release });
        using var session = fixture.Session;
        try
        {
            session.Request(fixture.Request("a"));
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
        Assert.False(session.IsAvailable);
        Assert.Empty(fixture.Presented);
    }

    /// <summary>引き継ぎ先も失敗したら、セッションのロックを放してから通知し、ランチャーを閉じる。</summary>
    [Fact]
    public void FallbackFaultIsReportedOutsideSessionLock()
    {
        var fixture = new Fixture(new FakeSurface { Fault = "create" }) { FallbackFaultsOnRequest = true };
        using var session = fixture.Session;
        var free = new ConcurrentQueue<bool>();
        session.Faulted += () => free.Enqueue(Task.Run(() => session.IsAvailable).Wait(TestTimeouts.Completion));
        using var launcher = CreateLauncher(session);
        launcher.Open();
        TestTimeouts.WaitUntil(() => !free.IsEmpty && !launcher.IsOpen);
        Assert.All(free, Assert.True);
    }

    /// <summary>
    /// 表示のどの段階で遅れても、その間に閉じる・止める・終了するが割り込めば、古いウィンドウを画面に出さず、
    /// 表示の成功も通知しない。止めた後に再開して出した新しい表示にも重ならない。
    /// </summary>
    [Theory]
    [MemberData(nameof(Interruptions))]
    public void DelayedShowNeverRevealsAfterInterruption(string step, string interruption)
    {
        using var release = new ManualResetEventSlim(false);
        var fixture = new Fixture(new FakeSurface { Block = release, BlockAt = step }, new FakeSurface());
        using var session = fixture.Session;
        var stale = fixture.Surfaces[0];
        try
        {
            session.Request(fixture.Request("stale"));
            Assert.True(stale.Entered.Wait(TestTimeouts.Completion));
            switch (interruption)
            {
                case "hide":
                    session.Hide();
                    break;
                case "pause":
                    session.SetEnabled(false);
                    session.SetEnabled(true);
                    session.Request(fixture.Request("next"));
                    TestTimeouts.WaitUntil(() => fixture.Presented.Count == 1);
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

        TestTimeouts.WaitUntil(() => interruption == "hide" ? stale.Hides == 1 : stale.Disposed);
        Assert.DoesNotContain("reveal", stale.Steps);
        Assert.Equal(step, stale.Steps.Last(value => value != "hide"));
        Assert.Equal(interruption == "pause" ? ["next"] : [], fixture.Presented);
        Assert.Empty(fixture.Fallbacks);
    }

    /// <summary>表示中の絵を動かした直後に要求が無効になったら、前の絵を新しい位置に残さない。</summary>
    [Fact]
    public void MisplacedVisibleFrameIsHiddenWhenSuperseded()
    {
        var steps = new FakeSurface { Misplaces = true };
        Assert.False(LauncherSequence.Show(steps, Frame(), () => steps.Steps.Last() != "place"));
        Assert.Equal(["draw", "present", "place", "hide"], steps.Steps);
    }

    /// <summary>
    /// 表示中のスワップチェーンを使い回すと Present だけで画面が変わる。その後に次の要求へ追い越されたら、残りの手順は
    /// 省いても表示の成功は通知する。Present の前なら画面は変わっていないので通知しない。
    /// </summary>
    [Theory]
    [InlineData("draw", false)]
    [InlineData("present", true)]
    [InlineData("place", true)]
    [InlineData("commit", true)]
    [InlineData("raise", true)]
    public void SupersededReuseReportsPresentedOncePixelsAreOnScreen(string step, bool reported)
    {
        using var release = new ManualResetEventSlim(true);
        var fixture = new Fixture(new FakeSurface { Block = release, BlockAt = step });
        using var session = fixture.Session;
        var surface = fixture.Surfaces[0];
        session.Request(fixture.Request("a"));
        TestTimeouts.WaitUntil(() => fixture.Presented.Count == 1);
        surface.Entered.Reset();
        release.Reset();
        try
        {
            session.Request(fixture.Request("b"));
            Assert.True(surface.Entered.Wait(TestTimeouts.Completion));
            session.Request(fixture.Request("c"));
        }
        finally
        {
            release.Set();
        }

        TestTimeouts.WaitUntil(() => fixture.Presented.Contains("c"));
        Assert.Equal(reported ? ["a", "b", "c"] : ["a", "c"], fixture.Presented);
        Assert.Equal(2, surface.Steps.Count(value => value == "reveal"));
        Assert.Equal(3, surface.Steps.Count(value => value == "draw"));
        Assert.Empty(fixture.Fallbacks);
    }

    /// <summary>最初の表示では、ウィンドウを見せる前のどの段階で次の要求に追い越されても、表示の成功を通知しない。</summary>
    [Theory]
    [InlineData("draw")]
    [InlineData("present")]
    [InlineData("place")]
    [InlineData("commit")]
    [InlineData("raise")]
    public void SupersededFirstShowIsNotReportedAsPresented(string step)
    {
        using var release = new ManualResetEventSlim(false);
        var fixture = new Fixture(new FakeSurface { Block = release, BlockAt = step });
        using var session = fixture.Session;
        try
        {
            session.Request(fixture.Request("a"));
            Assert.True(fixture.Surfaces[0].Entered.Wait(TestTimeouts.Completion));
            session.Request(fixture.Request("b"));
        }
        finally
        {
            release.Set();
        }

        TestTimeouts.WaitUntil(() => fixture.Presented.Contains("b"));
        Assert.Equal(["b"], fixture.Presented);
        Assert.Single(fixture.Surfaces[0].Steps, value => value == "reveal");
    }

    /// <summary>表示したまま別のスワップチェーンへ移るときは、Commit で切り替えるまで画面に出ていない。</summary>
    [Theory]
    [InlineData("present", false)]
    [InlineData("place", false)]
    [InlineData("commit", true)]
    [InlineData("raise", true)]
    public void SwitchedSurfaceIsOnScreenOnlyAfterCommit(string last, bool shown)
    {
        var steps = new FakeSurface();
        Assert.True(LauncherSequence.Show(steps, Frame(), () => true));
        var next = Frame(new(200, 0, 200, 120));
        Assert.Equal(shown, LauncherSequence.Show(steps, next, () => steps.Steps.Last() != last));
        Assert.Equal(last, steps.Steps.Last());
    }

    /// <summary>
    /// ドラッグ中に既存の経路へ移ると、元のウィンドウで押したボタンの解放は届かない。
    /// 引き継ぎ先に届く移動で選択やスクロールを動かさず、次の押下からは普通に操作できる。
    /// </summary>
    [Theory]
    [InlineData("show", false)]
    [InlineData("show", true)]
    [InlineData("wake", false)]
    [InlineData("wake", true)]
    public void FallbackDuringDragDoesNotLeaveDragStuck(string fault, bool scroll)
    {
        var fixture = new Fixture(new FakeSurface());
        using var session = fixture.Session;
        using var launcher = CreateListLauncher(session);
        launcher.Open();
        var surface = fixture.Surfaces[0];
        TestTimeouts.WaitUntil(() => surface.Steps.Contains("reveal"));
        if (scroll)
        {
            surface.OnLoop(() => surface.Raise(new(OverlayPointerKind.Down, launcher.WindowList!.Header.Center)));
            TestTimeouts.WaitUntil(() => surface.Steps.Count(step => step == "reveal") == 2);
        }

        var grid = launcher.Selection!.Grid;
        var bar = launcher.WindowList!.Scrollbar;
        Vec2 At(int step) => scroll ? new(bar.Center.X, bar.Y + bar.Height * step / 4.0)
            // パネルに隠れない下端の行を使う。
            : grid.CellRect(step, grid.Plan.Rows - 1).Center;
        object State() => scroll ? launcher.WindowList!.Scroll : launcher.Selection!.Range;
        Assert.Equal(scroll, bar.Height > 0);

        surface.Fault = fault;
        surface.OnLoop(() => surface.Raise(new(OverlayPointerKind.Down, At(1))));
        TestTimeouts.WaitUntil(() => fixture.Fallbacks.Count == 1 && fixture.Fallbacks.Single().Requests.Count == 1);
        // 引き継ぎの通知が終わるまで待つ。
        TestTimeouts.WaitUntil(() => surface.Disposed);
        var fallback = fixture.Fallbacks.Single();
        var before = State();
        fallback.Raise(new(OverlayPointerKind.Move, At(3)));
        fallback.Raise(new(OverlayPointerKind.Up, At(3)));
        fallback.Raise(new(OverlayPointerKind.Move, At(2)));
        Assert.Equal(before, State());
        Assert.Single(fallback.Requests);
        Assert.True(launcher.IsOpen);

        fallback.Raise(new(OverlayPointerKind.Down, At(2)));
        fallback.Raise(new(OverlayPointerKind.Move, At(3)));
        var dragged = State();
        Assert.NotEqual(before, dragged);
        fallback.Raise(new(OverlayPointerKind.Up, At(3)));
        fallback.Raise(new(OverlayPointerKind.Move, At(1)));
        Assert.Equal(dragged, State());
    }

    /// <summary>描画スレッドの失敗では、引き継ぎ先を作る前に、セッションのロックを持たずドラッグの中断を知らせる。</summary>
    [Fact]
    public void DragInterruptionPrecedesFallbackOutsideSessionLock()
    {
        var fixture = new Fixture(new FakeSurface { Fault = "show" });
        using var session = fixture.Session;
        var observed = new ConcurrentQueue<(bool Free, int Fallbacks)>();
        session.DragInterrupted += () => observed.Enqueue(
            (Task.Run(() => session.IsAvailable).Wait(TestTimeouts.Completion), fixture.Fallbacks.Count));
        session.Request(fixture.Request("a"));
        TestTimeouts.WaitUntil(() => fixture.Fallbacks.Count == 1);
        Assert.Equal([(true, 0)], observed);
    }

    /// <summary>
    /// 領域の外での解放がオーバーレイに届かなくても、グローバル通知の解放でドラッグが終わり、解放した位置まで反映する。
    /// 押下の配送が解放の通知より遅れたときは、解放より後の移動で終わる。
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void GlobalReleaseEndsDragWithoutOverlayUp(bool scroll, bool lateDown)
    {
        var presenter = new RecordingPresenter();
        using var launcher = CreateListLauncher(new LayeredLauncherPresenter(presenter));
        launcher.Open();
        if (scroll)
        {
            presenter.Raise(new(OverlayPointerKind.Down, launcher.WindowList!.Header.Center));
        }

        var area = launcher.Selection!.WorkArea;
        var bar = launcher.WindowList!.Scrollbar;
        var start = scroll ? new(bar.Center.X, bar.Y + 1) : launcher.Selection.Grid.CellRect(0, 0).Center;
        object State() => scroll ? launcher.WindowList!.Scroll : launcher.Selection!.Range;
        void Release() => launcher.HandleGlobalPointer(new(MouseButtonKind.Left, false, area.Right + 50,
            area.Bottom + 50, 20));
        if (lateDown)
        {
            Release();
        }

        presenter.Raise(new(OverlayPointerKind.Down, start, TimeMs: 10));
        var pressed = State();
        // 前回の押下に対する、遅れて届いた解放では終わらない。
        launcher.HandleGlobalPointer(new(MouseButtonKind.Left, false, (int)start.X, (int)start.Y, 5));
        Assert.Equal(pressed, State());
        Release();
        presenter.Raise(new(OverlayPointerKind.Move, start, TimeMs: 21));
        var released = State();
        Assert.NotEqual(pressed, released);
        presenter.Raise(new(OverlayPointerKind.Move, start, TimeMs: 22));
        Assert.Equal(released, State());
        Assert.True(launcher.IsOpen);
        LauncherPanelRenderer.ReleaseCurrent();
    }

    /// <summary>描画資源を失ったら 1 回だけ描き直し、続けて失ったら既存のオーバーレイへ移る。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void RecoverableFaultIsRedrawnOnce(int losses)
    {
        var fixture = new Fixture(new FakeSurface { Losses = losses });
        using var session = fixture.Session;
        session.Request(fixture.Request("a"));
        TestTimeouts.WaitUntil(() => losses == 1 ? fixture.Presented.Count == 1 : fixture.Fallbacks.Count == 1);
        Assert.Equal(2, fixture.Surfaces[0].Steps.Count(step => step == "draw"));
        Assert.Equal(losses - 1, fixture.Fallbacks.Count);
    }

    /// <summary>描画が遅れても途中の要求をためず、間に挟まった消去も省かない。</summary>
    [Fact]
    public void OnlyLatestRequestIsDrawnAndCoalescedHideStillReleases()
    {
        using var release = new ManualResetEventSlim(false);
        var fixture = new Fixture(new FakeSurface { Block = release });
        using var session = fixture.Session;
        var surface = fixture.Surfaces[0];
        try
        {
            session.Request(fixture.Request("a"));
            Assert.True(surface.Entered.Wait(TestTimeouts.Completion));
            session.Request(fixture.Request("b") with { Create = () => throw new InvalidOperationException() });
            session.Hide();
            session.Request(fixture.Request("c"));
        }
        finally
        {
            release.Set();
        }

        TestTimeouts.WaitUntil(() => !fixture.Presented.IsEmpty);
        Assert.Equal(["c"], fixture.Presented);
        Assert.Equal(1, surface.Hides);
        Assert.Empty(fixture.Fallbacks);
    }

    /// <summary>停止で両方の経路を片付け、再開後の最初の要求で DirectComposition からやり直す。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PauseReleasesEverythingAndResumeRetriesDirectComposition(bool fallBack)
    {
        var fixture = new Fixture(new FakeSurface { Fault = fallBack ? "create" : null }, new FakeSurface());
        using var session = fixture.Session;
        session.Request(fixture.Request("a"));
        TestTimeouts.WaitUntil(() => fallBack ? fixture.Fallbacks.Count == 1 : fixture.Presented.Count == 1);
        session.SetEnabled(false);
        Assert.False(session.IsAvailable);
        if (fallBack)
        {
            Assert.Equal(1, fixture.Fallbacks.Single().Disposals);
        }
        else
        {
            TestTimeouts.WaitUntil(() => fixture.Surfaces[0].Disposed);
            Assert.Equal(fixture.Surfaces[0].OwnerThread, fixture.Surfaces[0].DisposeThread);
        }

        session.Request(fixture.Request("b"));
        session.Hide();
        session.SetEnabled(true);
        Assert.Equal(1, fixture.Created);
        session.Request(fixture.Request("c"));
        TestTimeouts.WaitUntil(() => fixture.Presented.Contains("c"));
        Assert.Equal(fallBack ? 1 : 0, fixture.Fallbacks.Count);
        session.Dispose();
        session.Dispose();
        session.SetEnabled(true);
        session.Request(fixture.Request("d"));
        Assert.Equal(2, fixture.Created);
    }

    /// <summary>ランチャーのドラッグ選択と表示の成功の通知が、DirectComposition の経路でも整合する。</summary>
    [Fact]
    public void LauncherDragAndCloseWorkThroughSession()
    {
        var fixture = new Fixture(new FakeSurface());
        using var session = fixture.Session;
        using var launcher = CreateLauncher(session);
        launcher.Open();
        var surface = fixture.Surfaces[0];
        TestTimeouts.WaitUntil(() => surface.Steps.Contains("reveal"));
        var grid = launcher.Selection!.Grid;
        surface.OnLoop(() =>
        {
            surface.Raise(new(OverlayPointerKind.Down, grid.CellRect(0, 0).Center));
            surface.Raise(new(OverlayPointerKind.Move, grid.CellRect(1, 0).Center));
        });
        TestTimeouts.WaitUntil(() => launcher.Selection!.Cursor == new ZoneCell(1, 0));
        TestTimeouts.WaitUntil(() => surface.Frame?.Scene.Selection == launcher.Selection!.Bounds);
        Assert.Equal(new ZoneCell(0, 0), launcher.Selection!.Anchor);
        launcher.Handle(new((int)LauncherInput.Cancel));
        Assert.False(launcher.IsOpen);
        TestTimeouts.WaitUntil(() => surface.Hides == 1);
        Assert.Empty(fixture.Fallbacks);
    }

    /// <summary>小さい層を重ねた結果は全面を描く経路と同じ見た目になり、選択の移動では変わる層だけを作り直す。</summary>
    [Theory]
    [InlineData(OverlayTheme.Light, 1.0, false)]
    [InlineData(OverlayTheme.Dark, 1.5, true)]
    public void LayersComposeToRasterLauncherWithoutFullFrame(OverlayTheme theme, double scale, bool menuOpen)
    {
        var selection = new ZoneSelection(new(-1920, -200, 1920, 1040), new(8, 8), new(8, 8));
        var windows = new LauncherWindow[] { new(1, "Editor"), new(2, "Notes") };
        // コントローラーと同じく、開いている間は同じ文言を使い回す。
        var text = LauncherWindowListText.Create();
        LauncherWindowListLayout List(LauncherPanelLayout layout) => LauncherWindowListLayout.Create(
            selection.WorkArea, layout.Panel, scale, windows, [2], 0, true, "", 0, text);
        var expected = new LauncherPanelRenderer().Render(selection, "対象", scale, menuOpen, theme, _ => { }, List,
            windowText: text);
        var renderer = new LauncherPanelRenderer();
        LauncherPanelLayout? layout = null;
        var layers = renderer.RenderLayers(selection, "対象", scale, menuOpen, theme, value => layout = value, List,
            windowText: text);
        var area = selection.WorkArea;
        var actual = OverlayPainter.Launcher(selection, theme, scale);
        void Add(LauncherPanelLayer layer) => OverlayPainter.Composite(actual, layer.Frame, layer.Bounds.X - area.X,
            layer.Bounds.Y - area.Y);
        Add(layers.Label);
        var caster = layers.ShadowCaster!.Value;
        var shadow = OverlayPainter.CreatePanelShadow(caster.Width, caster.Height, scale);
        Add(shadow with { Bounds = new(caster.X + shadow.Bounds.X, caster.Y + shadow.Bounds.Y, 1, 1) });
        Add(layers.Panel!);
        Add(layers.WindowList!);
        // 重ねる順序をまとめたことによる整数の丸めだけが違う。
        Assert.All(expected.Pixels.Zip(actual.Pixels), pair => Assert.InRange(pair.First - pair.Second, -2, 2));
        Assert.NotNull(layout);
        Assert.InRange(renderer.RetainedPixelBytes, 1, expected.Pixels.LongLength / 2);

        var moved = renderer.RenderLayers(selection.Move(1, 0, true), "対象", scale, menuOpen, theme, _ => { }, List,
            windowText: text);
        Assert.Same(layers.Panel, moved.Panel);
        Assert.Same(layers.WindowList, moved.WindowList);
        Assert.NotSame(layers.Label, moved.Label);
        Assert.Equal(1, renderer.PanelBuildCount);
    }

    /// <summary>プリセットの行ごとパネルが出ない小さい画面では、パネルも影も渡さない。</summary>
    [Fact]
    public void MissingPanelHasNoPanelLayerOrShadow()
    {
        var selection = new ZoneSelection(new(0, 0, 60, 40), new(2, 1), new(0, 0));
        var layers = new LauncherPanelRenderer().RenderLayers(selection, "対象", 1, false, OverlayTheme.Light, _ => { });
        Assert.Null(layers.Panel);
        Assert.Null(layers.ShadowCaster);
        Assert.Null(layers.WindowList);
    }

    private static LauncherController CreateLauncher(ILauncherPresenter presenter) => new(
        new FakeInspector(), new FakeMonitors(), () => new(), presenter, (_, _, _) => { }, _ => { },
        HotkeyBindingsBuilder.Build(new PortableSettings().Hotkeys).Bindings, 999, () => OverlayTheme.Light);

    /// <summary>スクロールバーが出る数のウィンドウを一覧に持つランチャー。</summary>
    private static LauncherController CreateListLauncher(ILauncherPresenter presenter) => new(
        new ListInspector(), new ListMonitors(), () => new(), presenter, (_, _, _) => { }, _ => { }, [], 999,
        () => OverlayTheme.Light);

    private static LauncherFrame Frame() => Frame(_area);

    private static LauncherFrame Frame(PixelRect area) => new(
        LauncherScene.Create(new(area, new(2, 1), new(4, 4)), OverlayTheme.Light, 1, true),
        new(new(new(0, 0, 1, 1), OverlayPainter.Create(1, 1)), null, null, null));

    private sealed class ListInspector : IWindowInspector
    {
        public bool TryInspect(nint handle, [NotNullWhen(true)] out WindowSnapshot? snapshot)
        {
            snapshot = new(handle, "Editor", $"Window {handle}", 100, 0x00040000, 0, new(100, 100, 300, 200),
                new(100, 100, 300, 200), default, false, true, false, false);
            return true;
        }

        public nint GetForegroundWindow() => 1;
        public nint GetRootWindowAt(int x, int y) => 1;
        public IReadOnlyList<nint> GetTopLevelWindows() => [.. Enumerable.Range(1, 11).Select(value => (nint)value)];
    }

    private sealed class ListMonitors : IMonitorSource
    {
        public IReadOnlyList<MonitorInfo> GetMonitors() =>
            [new("main", new(0, 0, 1920, 1080), new(0, 0, 1920, 1080), 144, 144, true)];
    }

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
                var fallback = new FakeFallback { FaultsOnRequest = FallbackFaultsOnRequest };
                Fallbacks.Enqueue(fallback);
                return fallback;
            }, (_, state, _) => Diagnostics.Enqueue(state));
        }

        internal FakeSurface[] Surfaces { get; }
        internal LauncherSession Session { get; }
        internal bool FallbackFaultsOnRequest { get; init; }
        internal ConcurrentQueue<FakeFallback> Fallbacks { get; } = new();
        internal ConcurrentQueue<string> Diagnostics { get; } = new();
        /// <summary>表示の成功を通知した要求の名前。</summary>
        internal ConcurrentQueue<string> Presented { get; } = new();
        internal int Created => Volatile.Read(ref _created);

        internal LauncherRequest Request(string name) => new(_area, Frame,
            () => OverlayPainter.Create(_area.Width, _area.Height), () => Presented.Enqueue(name));
    }

    private sealed class FakeSurface : ILauncherSurface, ILauncherSteps
    {
        private readonly AutoResetEvent _wake = new(false);
        private readonly ConcurrentQueue<Action> _messages = new();
        private int _hides;
        private int _lost;
        private volatile bool _disposed;
        private volatile LauncherFrame? _frame;
        private volatile string? _fault;
        private PixelRect? _shownArea;
        private bool _visible;
        internal string? Fault { get => _fault; set => _fault = value; }
        /// <summary>描画資源を失う失敗を、最初の何回の描画で起こすか。</summary>
        internal int Losses { get; init; }
        internal bool Misplaces { get; init; }
        internal ManualResetEventSlim? Block { get; init; }
        /// <summary><see cref="Block"/> で待つ段階。</summary>
        internal string BlockAt { get; init; } = "draw";
        internal ConcurrentQueue<string> Steps { get; } = new();
        internal ManualResetEventSlim Entered { get; } = new(false);
        internal LauncherFrame? Frame => _frame;
        internal int Hides => Volatile.Read(ref _hides);
        internal bool Disposed => _disposed;
        internal ApartmentState Apartment { get; private set; }
        internal int OwnerThread { get; private set; }
        internal int DisposeThread { get; private set; }

        /// <summary>矩形が変わらなければ、結んであるスワップチェーンを使い回す。</summary>
        public bool IsOnScreen => _visible && _shownArea == _frame?.Scene.WorkArea;

        public event Action<OverlayPointer>? Pointer;

        internal void Raise(OverlayPointer pointer) => Pointer?.Invoke(pointer);

        /// <summary>ウィンドウ プロシージャと同じく、待機するスレッドの上で処理する。</summary>
        internal void OnLoop(Action action)
        {
            _messages.Enqueue(action);
            _wake.Set();
        }

        public bool Show(LauncherFrame frame, Func<bool> isCurrent)
        {
            Apartment = Thread.CurrentThread.GetApartmentState();
            OwnerThread = Environment.CurrentManagedThreadId;
            return LauncherSequence.Show(this, frame, isCurrent);
        }

        public void Draw(LauncherFrame frame)
        {
            _frame = frame;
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

        public bool Place(PixelRect bounds)
        {
            Step("place");
            return Misplaces;
        }

        public void Commit()
        {
            _shownArea = _frame!.Scene.WorkArea;
            Step("commit");
        }

        public void Raise() => Step("raise");

        public void Reveal()
        {
            _visible = true;
            Step("reveal");
        }

        public bool TryRecover(Exception exception) => exception is TimeoutException;

        public void Hide()
        {
            _visible = false;
            _shownArea = null;
            Steps.Enqueue("hide");
            Interlocked.Increment(ref _hides);
        }

        public void Run(Func<bool> process)
        {
            // "exit" は、停止の要求なしにループが戻る失敗。
            while (Fault != "exit")
            {
                while (_messages.TryDequeue(out var message))
                {
                    message();
                }

                if (!process())
                {
                    return;
                }

                _wake.WaitOne();
            }
        }

        public void Wake()
        {
            _wake.Set();
            // 最初の要求の起床通知は、作成の前後どちらに届くかが決まらないので、表示の後だけ失敗させる。
            if (Fault == "wake" && Steps.Contains("reveal"))
            {
                throw new InvalidOperationException();
            }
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
                Block?.Wait();
            }
        }
    }

    private sealed class FakeFallback : IOverlayPresenter
    {
        private int _hides;
        private volatile bool _available;
        internal bool FaultsOnRequest { get; init; }
        internal ConcurrentQueue<(PixelRect Bounds, Func<OverlayFrame> Paint, Action Presented)> Requests { get; } = new();
        internal int Hides => Volatile.Read(ref _hides);
        internal int Disposals { get; private set; }
        public bool IsAvailable => _available;
        public event Action<OverlayPointer>? Pointer;
        public event Action? Faulted;

        internal void Raise(OverlayPointer pointer) => Pointer?.Invoke(pointer);

        public void Request(PixelRect bounds, Func<OverlayFrame> paint) => throw new NotSupportedException();

        public void Request(PixelRect bounds, Func<OverlayFrame> paint, Action presented)
        {
            Requests.Enqueue((bounds, paint, presented));
            if (FaultsOnRequest)
            {
                Faulted?.Invoke();
                return;
            }

            _available = true;
        }

        public void Hide() => Interlocked.Increment(ref _hides);

        public void Dispose() => Disposals++;
    }
}
