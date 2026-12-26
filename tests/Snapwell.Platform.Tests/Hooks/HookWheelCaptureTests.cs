using System.Collections.Concurrent;
using Snapwell.Platform.Hooks;

namespace Snapwell.Platform.Tests.Hooks;

public sealed class HookWheelCaptureTests
{
    private const uint WmMouseWheel = 0x020A;
    private const uint WmMouseMove = 0x0200;

    private static uint MouseData(short delta) => unchecked((uint)(delta << 16));

    private static HookEvent ReadFirst(HookThread hooks)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (hooks.Events.WaitToReadAsync(timeout.Token).AsTask().GetAwaiter().GetResult())
        {
            if (hooks.Events.TryRead(out var value))
            {
                return value;
            }
        }

        throw new InvalidOperationException("no event");
    }

    [Fact]
    public void WheelPassesThroughWithoutAnEventWhileCaptureIsDisabled()
    {
        using var api = new SilentHookApi();
        using var hooks = new HookThread(new HotkeyMatcher(), 8, api);
        Assert.True(hooks.Start());

        Assert.False(hooks.WheelCaptureEnabled);
        Assert.False(hooks.ProcessWheel(WmMouseWheel, MouseData(120), 10, 20, 5));
        hooks.Enqueue(new(RawHookKind.Key, Detail: 1));

        // 後から積んだ目印が最初に届けば、ホイールのイベントは積まれていない。
        Assert.Equal(new KeyChord(1), ReadFirst(hooks));
        Assert.True(hooks.Stop());
    }

    [Theory]
    [InlineData(120)]
    [InlineData(-120)]
    [InlineData(30)]
    [InlineData(-30)]
    public void CapturedWheelIsSuppressedAndDeliveredWithItsSignedDelta(short delta)
    {
        using var api = new SilentHookApi();
        using var hooks = new HookThread(new HotkeyMatcher(), 8, api);
        hooks.WheelCaptureEnabled = true;
        Assert.True(hooks.Start());

        Assert.False(hooks.ProcessWheel(WmMouseMove, 0, 0, 0, 4));
        Assert.True(hooks.ProcessWheel(WmMouseWheel, MouseData(delta), -10, 20, 5));

        Assert.Equal(new MouseWheel(delta, -10, 20, 5), ReadFirst(hooks));
        Assert.True(hooks.Stop());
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

        public bool PostRehook(uint threadId) => true;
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
