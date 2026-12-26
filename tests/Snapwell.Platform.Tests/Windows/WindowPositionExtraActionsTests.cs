using Snapwell.Core.Geometry;
using Snapwell.Platform.Windows;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Snapwell.Platform.Tests.Windows;

/// <summary>最小化・常に手前・閉じる操作の契約を、実際のウィンドウに触れずに確かめる。</summary>
public sealed class WindowPositionExtraActionsTests
{
    [Fact]
    public void InvalidHandlesAreRejected()
    {
        IWindowPositionApi api = new Win32WindowPositionApi();

        Assert.False(api.Minimize(0));
        Assert.False(api.ToggleTopMost(0));
        Assert.False(api.CloseWindow(0));
    }

    [Theory]
    [InlineData(0, -1)]
    [InlineData((int)WINDOW_EX_STYLE.WS_EX_TOOLWINDOW, -1)]
    [InlineData((int)WINDOW_EX_STYLE.WS_EX_TOPMOST, -2)]
    [InlineData((int)(WINDOW_EX_STYLE.WS_EX_TOPMOST | WINDOW_EX_STYLE.WS_EX_TOOLWINDOW), -2)]
    public void TopMostToggleChoosesTheOppositeBand(int extendedStyle, int insertAfter) =>
        Assert.Equal(insertAfter, Win32WindowPositionApi.GetTopMostInsertAfter(extendedStyle));

    [Fact]
    public void TopMostToggleKeepsPositionSizeAndFocus() => Assert.Equal(
        SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE,
        Win32WindowPositionApi.TopMostFlags);

    [Fact]
    public void ImplementationsWithoutTheWheelActionsDoNothing()
    {
        IWindowPositionApi api = new MoveOnly();

        Assert.False(api.Minimize(1));
        Assert.False(api.ToggleTopMost(1));
        Assert.False(api.CloseWindow(1));
    }

    private sealed class MoveOnly : IWindowPositionApi
    {
        public bool Restore(nint handle) => true;
        public bool SetBounds(nint handle, PixelRect bounds, bool positionOnly) => true;
        public bool SetBoundsAsync(nint handle, PixelRect bounds) => true;
        public bool ApplyBatch(IReadOnlyList<NativeWindowPlacement> placements, bool positionOnly) => true;
    }
}
