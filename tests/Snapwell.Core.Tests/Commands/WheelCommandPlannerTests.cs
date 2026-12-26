using Snapwell.Core.Commands;
using Snapwell.Core.Geometry;
using Snapwell.Core.Layout;
using Snapwell.Core.Snapping;

namespace Snapwell.Core.Tests.Commands;

public sealed class WheelCommandPlannerTests
{
    private static readonly MonitorArea[] _monitors = [new("main", new(0, 0, 1920, 1040), 1)];
    private static readonly PixelRect _current = new(760, 320, 400, 400);
    private static readonly Spacing _spacing = new(8, 8);

    private static PixelRect? Fraction(double x0, double x1, bool canResize = true) => CommandPlanner.PlanFraction(
        _current, canResize, _monitors, GridPlan.EightByEight, _spacing, x0, x1, 0, 1);

    [Fact]
    public void HalfFractionMatchesTheHalfCommand()
    {
        var command = CommandPlanner.Plan(WindowCommand.LeftHalf, _current, true, _monitors, GridPlan.EightByEight,
            _spacing);

        Assert.Equal(command, Fraction(0, 0.5));
    }

    [Fact]
    public void ThirdsKeepGapsAndEdges()
    {
        var left = Fraction(0, 1d / 3)!.Value;
        var center = Fraction(1d / 3, 2d / 3)!.Value;
        var right = Fraction(2d / 3, 1)!.Value;

        Assert.Equal(new PixelRect(8, 8, 629, 1024), left);
        Assert.Equal(8, center.X - left.Right);
        Assert.Equal(8, right.X - center.Right);
        Assert.Equal(1912, right.Right);
        Assert.Equal(right.Right - left.X, Fraction(0, 2d / 3)!.Value.Width + 8 + right.Width);
    }

    [Fact]
    public void FixedSizeWindowIsCenteredInTheFraction()
    {
        var target = Fraction(0, 0.5, canResize: false)!.Value;

        Assert.Equal(new PixelRect(282, 320, 400, 400), target);
    }

    [Fact]
    public void UniformResizeMovesEveryEdgeByOneCell()
    {
        var grown = CommandPlanner.PlanUniformResize(_current, true, _monitors, GridPlan.EightByEight, _spacing, 1);
        var shrunk = CommandPlanner.PlanUniformResize(_current, true, _monitors, GridPlan.EightByEight, _spacing, -1);

        // 1 段は横 (1904 + 8) / 8 = 239、縦 (1024 + 8) / 8 = 129。
        Assert.Equal(new PixelRect(521, 191, 878, 658), grown);
        Assert.Equal(new PixelRect(844, 449, 231, 142), shrunk);
    }

    [Fact]
    public void UniformResizeStaysInsideTheWorkAreaAndAboveOneCell()
    {
        var full = CommandPlanner.PlanUniformResize(new(0, 0, 1900, 1000), true, _monitors, GridPlan.EightByEight,
            _spacing, 1);
        var minimum = CommandPlanner.PlanUniformResize(new(100, 100, 10, 10), true, _monitors,
            GridPlan.EightByEight, _spacing, -1);

        Assert.Equal(new PixelRect(8, 8, 1904, 1024), full);
        Assert.Equal((231, 121), (minimum!.Value.Width, minimum.Value.Height));
        Assert.True(minimum.Value.X >= 8 && minimum.Value.Y >= 8);
    }

    [Fact]
    public void UniformResizeRefusesFixedSizeWindowsAndOpenWheelHasNoTarget()
    {
        Assert.Null(CommandPlanner.PlanUniformResize(_current, false, _monitors, GridPlan.EightByEight, _spacing, 1));
        Assert.Null(CommandPlanner.Plan(WindowCommand.OpenWheel, _current, true, _monitors, GridPlan.EightByEight,
            _spacing));
        Assert.Equal(new KeyChordSpec(ChordModifiers.Control | ChordModifiers.Alt, 0x45),
            DefaultHotkeys.Create()[WindowCommand.OpenWheel]);
    }
}
