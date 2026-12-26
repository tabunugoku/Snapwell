using System.Collections.Concurrent;
using Snapwell.Platform.Hooks;

namespace Snapwell.Platform.Tests.Hooks;

public sealed class HookWheelTriggerTests
{
    private const uint RightDown = 0x0204;
    private const uint RightUp = 0x0205;
    private const uint Control = 0x11;
    private const uint Alt = 0x12;
    private const uint Shift = 0x10;
    private const uint LeftWin = 0x5B;

    [Fact]
    public void NothingIsSuppressedWhileTheTriggerIsOff()
    {
        using var fixture = new Fixture(Alt);

        Assert.Equal(KeyModifiers.None, fixture.Hooks.WheelTriggerModifiers);
        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightDown, 1, 2, 3));
        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightUp, 1, 2, 4));
        fixture.AssertNoTriggerEvent();
    }

    [Fact]
    public void ExactModifiersSuppressBothButtonsAndRequestTheDummyKey()
    {
        using var fixture = new Fixture(Alt);
        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.Alt;

        Assert.True(fixture.Hooks.ProcessWheelTrigger(RightDown, -10, 20, 5));
        Assert.True(fixture.Dummy.Sent.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(fixture.Hooks.ProcessWheelTrigger(RightUp, -12, 22, 9));

        var generation = fixture.Hooks.WheelTriggerGeneration;
        Assert.Equal(new WheelTrigger(true, -10, 20, 5, generation), fixture.Read());
        Assert.Equal(new WheelTrigger(false, -12, 22, 9), fixture.Read());
    }

    [Theory]
    [InlineData(KeyModifiers.Alt, new uint[] { Control, Alt })]
    [InlineData(KeyModifiers.Alt, new uint[] { Alt, Shift })]
    [InlineData(KeyModifiers.Alt, new uint[] { Alt, LeftWin })]
    [InlineData(KeyModifiers.Alt, new uint[0])]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt, new uint[] { Alt })]
    [InlineData(KeyModifiers.Shift | KeyModifiers.Alt, new uint[] { Control, Alt })]
    public void OtherModifierCombinationsPassThrough(KeyModifiers trigger, uint[] held)
    {
        using var fixture = new Fixture(held);
        fixture.Hooks.WheelTriggerModifiers = trigger;

        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 1));
        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightUp, 0, 0, 2));
        fixture.AssertNoTriggerEvent();
    }

    [Theory]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt, new uint[] { Control, Alt })]
    [InlineData(KeyModifiers.Shift | KeyModifiers.Alt, new uint[] { Shift, Alt })]
    public void CombinedTriggersMatch(KeyModifiers trigger, uint[] held)
    {
        using var fixture = new Fixture(held);
        fixture.Hooks.WheelTriggerModifiers = trigger;

        Assert.True(fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 1));
    }

    [Fact]
    public void ReleasingTheModifierFirstStillSuppressesTheButtonUp()
    {
        using var fixture = new Fixture(Alt);
        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.Alt;
        fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 1);
        fixture.Held.Clear();

        Assert.True(fixture.Hooks.ProcessWheelTrigger(RightUp, 4, 5, 2));
        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightUp, 4, 5, 3));
        fixture.Read();
        Assert.Equal(new WheelTrigger(false, 4, 5, 2), fixture.Read());
    }

    // ロック画面などで解放を取り逃したあと、次の通常の右クリックを半分だけ握りつぶさない。
    [Fact]
    public void AnUnmatchedPressForgetsALostRelease()
    {
        using var fixture = new Fixture(Alt);
        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.Alt;
        fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 1);
        fixture.Held.Clear();

        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 2));
        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightUp, 0, 0, 3));
    }

    // 一時停止や設定の変更が押下の直後に起きても、対の解放だけをアプリへ通さない。
    [Theory]
    [InlineData(KeyModifiers.None)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt)]
    public void ChangingTheTriggerMidHoldStillSuppressesTheButtonUp(KeyModifiers changed)
    {
        using var fixture = new Fixture(Alt);
        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.Alt;
        fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 1);

        fixture.Hooks.WheelTriggerModifiers = changed;

        Assert.True(fixture.Hooks.ProcessWheelTrigger(RightUp, 0, 0, 2));
        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 3));
        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightUp, 0, 0, 4));
    }

    // 張り直すと解放を受け取れない場合があるため、押下中なら取り消しを配送する。
    // 届いた解放は、確定させずに握りつぶしてコンテキストメニューを出さない。
    [Fact]
    public void RehookingDuringAHoldCancelsAndStillSuppressesTheButtonUp()
    {
        using var fixture = new Fixture(Alt);
        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.Alt;
        fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 1);
        fixture.Read();

        fixture.Rehook();

        var cancel = Assert.IsType<WheelTrigger>(fixture.Read());
        Assert.True(cancel.Cancelled);
        Assert.False(cancel.IsDown);
        // 解放の前にもう一度張り直しても、抑止は残り、取り消しは重ねない。
        fixture.Rehook();
        Assert.True(fixture.Hooks.ProcessWheelTrigger(RightUp, 0, 0, 2));
        fixture.AssertNoTriggerEvent();
        fixture.Held.Clear();
        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 3));
        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightUp, 0, 0, 4));
    }

    // 解放が本当に失われた場合は、次の押下で抑止の予約を上書きする。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewPressAfterARehookReplacesThePendingSuppression(bool matching)
    {
        using var fixture = new Fixture(Alt);
        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.Alt;
        fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 1);
        fixture.Read();
        fixture.Rehook();
        fixture.Read();
        if (!matching)
        {
            fixture.Held.Clear();
        }

        Assert.Equal(matching, fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 2));
        Assert.Equal(matching, fixture.Hooks.ProcessWheelTrigger(RightUp, 0, 0, 3));

        if (matching)
        {
            Assert.True(Assert.IsType<WheelTrigger>(fixture.Read()).IsDown);
            var release = Assert.IsType<WheelTrigger>(fixture.Read());
            Assert.False(release.IsDown);
            Assert.False(release.Cancelled);
        }
        else
        {
            fixture.AssertNoTriggerEvent();
        }
    }

    [Fact]
    public void RehookingWithoutAHoldDeliversNothing()
    {
        using var fixture = new Fixture(Alt);
        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.Alt;

        fixture.Rehook();

        fixture.AssertNoTriggerEvent();
    }

    [Fact]
    public void EveryTriggerChangeAdvancesTheGenerationStampedOnThePress()
    {
        using var fixture = new Fixture(Alt);
        var initial = fixture.Hooks.WheelTriggerGeneration;

        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.Alt;
        var first = fixture.Hooks.WheelTriggerGeneration;
        // 同じ値の再適用 (端末状態の再読込) では、配送中の押下を捨てない。
        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.Alt;
        Assert.Equal(first, fixture.Hooks.WheelTriggerGeneration);
        fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 1);
        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.None;
        var off = fixture.Hooks.WheelTriggerGeneration;
        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.Alt;

        Assert.True(first > initial);
        Assert.True(off > first);
        Assert.True(fixture.Hooks.WheelTriggerGeneration > off);
        Assert.Equal(first, Assert.IsType<WheelTrigger>(fixture.Read()).Generation);
    }

    [Fact]
    public void StoppingForgetsTheHeldButton()
    {
        using var fixture = new Fixture(Alt);
        fixture.Hooks.WheelTriggerModifiers = KeyModifiers.Alt;
        fixture.Hooks.ProcessWheelTrigger(RightDown, 0, 0, 1);

        Assert.True(fixture.Hooks.Stop());

        Assert.False(fixture.Hooks.ProcessWheelTrigger(RightUp, 0, 0, 2));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly SilentHookApi _api = new();
        internal readonly HashSet<uint> Held;
        internal readonly FakeDummyKeys Dummy = new();
        internal readonly HookThread Hooks;

        internal Fixture(params uint[] held)
        {
            Held = [.. held];
            Hooks = new(new HotkeyMatcher(), 8, _api, Dummy, isKeyDown: Held.Contains);
            Assert.True(Hooks.Start());
        }

        // 張り直しはフックのスレッドで実行するので、メッセージとして積む。
        internal void Rehook()
        {
            var rehooked = new ManualResetEventSlim(false);
            Hooks.Rehooked += _ => rehooked.Set();
            _api.PostRehook(1);
            Assert.True(rehooked.Wait(TimeSpan.FromSeconds(5)));
        }

        internal HookEvent Read()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Hooks.Events.WaitToReadAsync(timeout.Token).AsTask().GetAwaiter().GetResult())
            {
                if (Hooks.Events.TryRead(out var value))
                {
                    return value;
                }
            }

            throw new InvalidOperationException("no event");
        }

        // 後から積んだ目印が最初に届けば、ホイール起動のイベントは積まれていない。
        internal void AssertNoTriggerEvent()
        {
            Hooks.Enqueue(new(RawHookKind.Key, Detail: 1));
            Assert.Equal(new KeyChord(1), Read());
        }

        public void Dispose()
        {
            Hooks.Dispose();
            _api.Dispose();
            Dummy.Sent.Dispose();
        }
    }

    private sealed class FakeDummyKeys : IDummyKeySender
    {
        internal readonly ManualResetEventSlim Sent = new(false);

        public bool Send()
        {
            Sent.Set();
            return true;
        }
    }

    // 実際のフックを登録しない。停止の依頼が来るまでメッセージループを待たせる。
    private sealed class SilentHookApi : IHookApi, IDisposable
    {
        private readonly BlockingCollection<uint> _messages = [];
        private int _handles;

        public uint GetThreadId() => 1;
        public void CreateMessageQueue() { }
        public nint RegisterEvent(uint eventId, nint callback) => ++_handles;
        public nint RegisterMouse(nint callback) => ++_handles;
        public nint RegisterKeyboard(nint callback) => ++_handles;
        public bool UnregisterEvent(nint hook) => true;
        public bool UnregisterLowLevel(nint hook) => true;

        public int ReadAndDispatchMessage(out uint messageId)
        {
            messageId = _messages.Take();
            return messageId == 0 ? 0 : 1;
        }

        public bool PostQuit(uint threadId)
        {
            _messages.Add(0);
            return true;
        }

        public bool PostRehook(uint threadId)
        {
            _messages.Add(HookMessages.Rehook);
            return true;
        }
        public uint GetTickCount() => 0;

        public bool TryGetLastInputTick(out uint tick)
        {
            tick = 0;
            return true;
        }

        public bool IsNonModifierKeyDown() => false;

        public bool TryGetCursorPosition(out int x, out int y)
        {
            x = y = 0;
            return true;
        }

        public void Dispose() => _messages.Dispose();
    }
}
