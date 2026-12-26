using Snapwell.App.Overlay;

namespace Snapwell.App.Tests.Overlay;

/// <summary>Win32 に触れず、表示時の最前面の維持と失敗の隔離を検証する。</summary>
public sealed class OverlayZOrderTests
{
    /// <summary>初回と Hide 後の表示では状態にかかわらず昇格し、通常のログは残さない。</summary>
    [Fact]
    public void EveryDisplayStartRaisesWithoutLogging()
    {
        var api = new FakeApi { IsTopmost = false, HasWindowAbove = true };
        var lines = new List<string>();
        var order = Create(api, lines);

        for (var index = 0; index < 3; index++)
        {
            order.Show();
            order.Hide();
        }

        Assert.Equal(3, api.Raises);
        Assert.Equal(0, api.Checks);
        Assert.Empty(lines);
    }

    /// <summary>TOPMOST の喪失または別の窓の割り込みを一度だけ修復して一行に残す。</summary>
    [Theory]
    [InlineData(false, false, "zorder-topmost-lost")]
    [InlineData(true, true, "zorder-window-above")]
    [InlineData(false, true, "zorder-topmost-lost")]
    public void DisplacementRaisesAndLogsOnce(bool topmost, bool above, string reason)
    {
        var api = new FakeApi();
        var lines = new List<string>();
        var order = Create(api, lines);
        order.Show();
        // 対象の活性化などが表示開始の後に起きた場合を再現する。
        api.IsTopmost = topmost;
        api.HasWindowAbove = above;
        order.Show();
        order.Show();

        Assert.Equal(2, api.Raises);
        var line = Assert.Single(lines);
        Assert.StartsWith("1970-01-01T00:00:00", line);
        Assert.Contains($"generation=42 state={reason}", line);
        Assert.Equal(1, line.Count(character => character == '\n'));
    }

    /// <summary>通常の描画更新では安い確認だけで戻り、昇格と記録を繰り返さない。</summary>
    [Fact]
    public void HealthyFramesDoNotRaiseOrLog()
    {
        var api = new FakeApi();
        var lines = new List<string>();
        var order = Create(api, lines);
        order.Show();
        for (var index = 0; index < 120; index++)
        {
            order.Show();
        }

        Assert.Equal(1, api.Raises);
        Assert.Equal(120, api.Checks);
        Assert.Empty(lines);
    }

    /// <summary>失敗の戻り値と例外を隔離し、更新ごとの再試行を避けてから再度修復する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RaiseFailureDoesNotEscapeAndCanRecover(bool throws)
    {
        var api = new FakeApi();
        var lines = new List<string>();
        long now = 0;
        var order = Create(api, lines, () => now);
        order.Show();
        api.IsTopmost = false;
        api.FailRaise = true;
        api.ThrowOnRaise = throws;
        order.Show();
        order.Show();
        Assert.Equal(2, api.Raises);
        Assert.Empty(lines);

        api.FailRaise = false;
        api.ThrowOnRaise = false;
        now = 250;
        order.Show();
        Assert.Equal(3, api.Raises);
        Assert.Single(lines);
    }

    /// <summary>初回昇格の失敗後でも、次の表示開始は待ち時間なしで昇格する。</summary>
    [Fact]
    public void NewDisplayBypassesFailureCooldown()
    {
        var api = new FakeApi { FailRaise = true };
        var lines = new List<string>();
        var order = Create(api, lines, () => 0);
        order.Show();
        order.Hide();
        api.FailRaise = false;
        order.Show();
        Assert.Equal(2, api.Raises);
        Assert.Empty(lines);
    }

    /// <summary>状態の確認または診断の例外も描画の外へ漏らさない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckAndDiagnosticFailuresDoNotEscape(bool diagnosticFails)
    {
        var api = new FakeApi();
        var order = new OverlayZOrder(api, 42, (_, _, _) => throw new IOException());
        order.Show();
        api.HasWindowAbove = true;
        api.ThrowOnCheck = !diagnosticFails;
        order.Show();
        Assert.Equal(diagnosticFails ? 2 : 1, api.Raises);
    }

    /// <summary>昇格しても遮蔽が残る環境では、再試行に待ちを置き、ログを繰り返さない。</summary>
    [Fact]
    public void UnresolvedWindowAboveBacksOffAndLogsOnce()
    {
        var now = 0L;
        var lines = new List<string>();
        var api = new FakeApi { StickyAbove = true };
        var order = Create(api, lines, () => now);
        order.Show();
        api.HasWindowAbove = true;
        order.Show();
        Assert.Equal(2, api.Raises);
        Assert.Single(lines);
        now += 500;
        order.Show();
        Assert.Equal(2, api.Raises);
        now += 600;
        order.Show();
        Assert.Equal(3, api.Raises);
        Assert.Single(lines);
    }

    /// <summary>表示中の Preview の下に Interactive がいる逆転は、上に窓が無くても下げ直して一度だけ記録する。</summary>
    [Fact]
    public void InvertedPreviewIsLoweredAgain()
    {
        var api = new FakeApi();
        var lines = new List<string>();
        var order = Create(api, lines);
        order.Show();
        api.HasInteractiveBelow = true;
        order.Show();
        order.Show();

        Assert.Equal(2, api.Raises);
        Assert.Contains("state=zorder-inverted", Assert.Single(lines));
    }

    /// <summary>初回の配置と競合して Interactive が下に回った場合は、その場で一度だけ置き直す。</summary>
    [Fact]
    public void InversionFoundAfterFirstRaiseIsRepositionedOnce()
    {
        var lines = new List<string>();
        var api = new FakeApi { InvertedByNextRaise = true };
        var order = Create(api, lines);

        order.Show();

        Assert.Equal(2, api.Raises);
        Assert.False(api.HasInteractiveBelow);
        Assert.Empty(lines);
    }

    /// <summary>ほかの理由の再試行待ちの間でも逆転は直し、直せない逆転は待ってから試し直す。</summary>
    [Fact]
    public void InversionBypassesCooldownUntilItStaysUnresolved()
    {
        var now = 0L;
        var lines = new List<string>();
        var api = new FakeApi { StickyAbove = true };
        var order = Create(api, lines, () => now);
        order.Show();
        api.HasWindowAbove = true;
        order.Show();

        api.HasInteractiveBelow = true;
        api.StickyInversion = true;
        order.Show();
        order.Show();
        Assert.Equal(3, api.Raises);

        now = 1000;
        order.Show();
        Assert.Equal(4, api.Raises);
    }

    /// <summary>Preview は表示中の Interactive の直下、無ければ TOPMOST の先頭へ置く。</summary>
    [Theory]
    [InlineData(true, 20)]
    [InlineData(false, -1)]
    public void PreviewIsPlacedBelowShownInteractive(bool shown, int expected)
    {
        KeyValuePair<nint, OverlayLayer>[] overlays =
            [new(10, OverlayLayer.Preview), new(20, OverlayLayer.Interactive)];
        var placed = new List<nint>();

        Assert.True(OverlayLayering.Raise(OverlayLayer.Preview, overlays, _ => shown, after =>
        {
            placed.Add(after);
            return true;
        }));

        Assert.Equal((nint)expected, Assert.Single(placed));
    }

    /// <summary>直下への配置が失敗したら、TOPMOST の先頭へ戻す。</summary>
    [Fact]
    public void PreviewFallsBackToTopmostWhenInsertFails()
    {
        KeyValuePair<nint, OverlayLayer>[] overlays = [new(20, OverlayLayer.Interactive)];
        var placed = new List<nint>();

        Assert.True(OverlayLayering.Raise(OverlayLayer.Preview, overlays, _ => true, after =>
        {
            placed.Add(after);
            return after == OverlayLayering.Topmost;
        }));

        Assert.Equal([20, OverlayLayering.Topmost], placed);
    }

    /// <summary>Interactive は他のオーバーレイがあっても TOPMOST の先頭へ置く。</summary>
    [Fact]
    public void InteractiveAlwaysRaisesToTopmost()
    {
        KeyValuePair<nint, OverlayLayer>[] overlays = [new(20, OverlayLayer.Interactive)];
        var placed = new List<nint>();

        OverlayLayering.Raise(OverlayLayer.Interactive, overlays, _ => true, after =>
        {
            placed.Add(after);
            return true;
        });

        Assert.Equal(OverlayLayering.Topmost, Assert.Single(placed));
    }

    /// <summary>自分の窓は Interactive の上の Preview だけが遮蔽物で、非表示の窓は数えない。</summary>
    [Theory]
    [InlineData("Interactive", "Preview", true, true)]
    [InlineData("Interactive", "Interactive", true, false)]
    [InlineData("Preview", "Interactive", true, false)]
    [InlineData("Preview", "Preview", true, false)]
    [InlineData("Interactive", null, true, true)]
    [InlineData("Preview", null, true, true)]
    [InlineData("Interactive", "Preview", false, false)]
    [InlineData("Preview", null, false, false)]
    public void ObstructionFollowsLayers(string self, string? above, bool visible, bool expected)
    {
        OverlayLayer? layer = above is null ? null : Enum.Parse<OverlayLayer>(above);
        Assert.Equal(expected, OverlayLayering.Obstructs(Enum.Parse<OverlayLayer>(self), layer, visible));
    }

    private static OverlayZOrder Create(FakeApi api, List<string> lines, Func<long>? milliseconds = null) =>
        new(api, 42, (generation, state, exception) =>
            lines.Add(LauncherLog.Format(DateTimeOffset.UnixEpoch, generation, state, exception)), milliseconds);

    private sealed class FakeApi : IOverlayZOrderApi
    {
        private bool _isTopmost = true;
        internal int Raises { get; private set; }
        internal int Checks { get; private set; }
        internal bool FailRaise { get; set; }
        internal bool ThrowOnRaise { get; set; }
        internal bool ThrowOnCheck { get; set; }
        internal bool StickyAbove { get; set; }

        public bool IsTopmost
        {
            get
            {
                Checks++;
                return ThrowOnCheck ? throw new InvalidOperationException() : _isTopmost;
            }
            set => _isTopmost = value;
        }

        public bool HasWindowAbove { get; set; }

        public bool HasInteractiveBelow { get; set; }

        internal bool StickyInversion { get; set; }
        internal bool InvertedByNextRaise { get; set; }

        public bool TryRaise()
        {
            Raises++;
            if (ThrowOnRaise)
            {
                throw new InvalidOperationException();
            }

            if (FailRaise)
            {
                return false;
            }

            _isTopmost = true;
            HasWindowAbove = StickyAbove;
            HasInteractiveBelow = StickyInversion || InvertedByNextRaise;
            InvertedByNextRaise = false;
            return true;
        }
    }
}
