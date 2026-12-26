using Snapwell.Core.Geometry;
using Snapwell.Core.Wheel;

namespace Snapwell.Core.Tests.Wheel;

public sealed class WindowRestoreHistoryTests
{
    private static readonly PixelRect _original = new(100, 100, 600, 400);
    private static readonly PixelRect _first = new(0, 0, 960, 1040);
    private static readonly PixelRect _second = new(960, 0, 960, 1040);

    [Fact]
    public void ConsecutiveSnapsKeepTheFirstBounds()
    {
        var history = new WindowRestoreHistory();
        history.RecordBeforeMove(1, _original, true);
        history.RecordLanded(1, _first);
        history.RecordBeforeMove(1, _first, false);
        history.RecordLanded(1, _second);

        Assert.True(history.TryPopRestore(1, out var entry));
        Assert.Equal(new RestoreEntry(_original, true), entry);
        Assert.False(history.TryPeek(1, out _));
    }

    [Fact]
    public void ManualMoveReplacesTheRecordedBounds()
    {
        var history = new WindowRestoreHistory();
        history.RecordBeforeMove(1, _original, false);
        history.RecordLanded(1, _first);
        var moved = new PixelRect(30, 40, 500, 300);
        history.RecordBeforeMove(1, moved, false);

        Assert.True(history.TryPeek(1, out var entry));
        Assert.Equal(moved, entry.Bounds);
    }

    [Fact]
    public void RemoveAndCapacityDiscardRecords()
    {
        var history = new WindowRestoreHistory();
        for (var handle = 1; handle <= WindowRestoreHistory.Capacity + 1; handle++)
        {
            history.RecordBeforeMove(handle, _original, false);
        }

        Assert.False(history.TryPeek(1, out _));
        Assert.True(history.TryPeek(2, out _));
        Assert.True(history.TryPeek(WindowRestoreHistory.Capacity + 1, out _));
        history.Remove(2);
        Assert.False(history.TryPeek(2, out _));
    }

    [Fact]
    public void LandingWithoutARecordIsIgnored()
    {
        var history = new WindowRestoreHistory();
        history.RecordLanded(1, _first);

        Assert.False(history.TryPopRestore(1, out _));
    }
}
