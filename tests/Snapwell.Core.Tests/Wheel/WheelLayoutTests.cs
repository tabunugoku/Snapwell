using Snapwell.Core.Geometry;
using Snapwell.Core.Wheel;

namespace Snapwell.Core.Tests.Wheel;

public sealed class WheelLayoutTests
{
    private static readonly Vec2 _center = new(1000, 800);

    private static WheelHit Hit(double degrees, double radius, WheelSubmenu open = WheelSubmenu.None,
        double scale = 1)
    {
        var point = new Vec2(_center.X + radius * scale * Math.Cos(degrees * Math.PI / 180),
            _center.Y + radius * scale * Math.Sin(degrees * Math.PI / 180));
        return WheelLayout.HitTest(point, _center, scale, open);
    }

    [Theory]
    [InlineData(-90, WheelAction.TopHalf, WheelAction.Fill)]
    [InlineData(-45, WheelAction.TopRightQuarter, WheelAction.GrowUniform)]
    [InlineData(0, WheelAction.RightHalf, WheelAction.NextMonitor)]
    [InlineData(45, WheelAction.BottomRightQuarter, WheelAction.ShrinkUniform)]
    [InlineData(90, WheelAction.BottomHalf, WheelAction.Center)]
    [InlineData(135, WheelAction.BottomLeftQuarter, WheelAction.Restore)]
    [InlineData(180, WheelAction.LeftHalf, WheelAction.Thirds)]
    [InlineData(-180, WheelAction.LeftHalf, WheelAction.Thirds)]
    [InlineData(-135, WheelAction.TopLeftQuarter, WheelAction.DisplayLayouts)]
    public void RingsMapEightDirectionsIncludingSectorEdges(double degrees, WheelAction inner, WheelAction outer)
    {
        foreach (var offset in new[] { -22.49, 0, 22.49 })
        {
            Assert.Equal(inner, Hit(degrees + offset, 60).Action);
            Assert.Equal(outer, Hit(degrees + offset, 125).Action);
        }
    }

    [Fact]
    public void SectorBoundaryBelongsToTheClockwiseSector()
    {
        Assert.Equal(WheelAction.TopRightQuarter, Hit(-67.5, 60).Action);
        Assert.Equal(WheelAction.TopLeftQuarter, Hit(-157.5, 60).Action);
        Assert.Equal(WheelAction.LeftHalf, Hit(157.5, 60).Action);
    }

    [Theory]
    [InlineData(0, WheelAction.None, true)]
    [InlineData(34, WheelAction.None, true)]
    [InlineData(37, WheelAction.None, false)]
    [InlineData(38, WheelAction.RightHalf, false)]
    [InlineData(96, WheelAction.RightHalf, false)]
    [InlineData(98, WheelAction.None, false)]
    [InlineData(100, WheelAction.NextMonitor, false)]
    [InlineData(152, WheelAction.NextMonitor, false)]
    public void RadiusBoundariesSelectHubRingsAndGaps(double radius, WheelAction action, bool hub)
    {
        var hit = WheelLayout.HitTest(new(_center.X + radius, _center.Y), _center, 1, WheelSubmenu.None);

        Assert.Equal(action, hit.Action);
        Assert.Equal(hub, hit.IsHub);
        Assert.False(hit.IsOutside);
    }

    [Theory]
    [InlineData(150, WheelSubmenu.Thirds, WheelAction.RightThird)]
    [InlineData(180, WheelSubmenu.Thirds, WheelAction.CenterThird)]
    [InlineData(-180, WheelSubmenu.Thirds, WheelAction.CenterThird)]
    [InlineData(-150, WheelSubmenu.Thirds, WheelAction.LeftThird)]
    [InlineData(180, WheelSubmenu.DisplayLayouts, WheelAction.ArrangeColumns)]
    [InlineData(-150, WheelSubmenu.DisplayLayouts, WheelAction.ArrangeRows)]
    [InlineData(-120, WheelSubmenu.DisplayLayouts, WheelAction.ArrangeGrid)]
    [InlineData(-90, WheelSubmenu.DisplayLayouts, WheelAction.ArrangeMainAndStack)]
    public void SubRingsExposeThirdsAndLayoutsAtEveryScale(double degrees, WheelSubmenu open, WheelAction action)
    {
        foreach (var scale in new[] { 1.0, 1.5, 2.0 })
        {
            foreach (var radius in new[] { 156.01, 182, 207.99 })
            {
                var hit = Hit(degrees, radius, open, scale);
                Assert.Equal(action, hit.Action);
                Assert.Equal(open, hit.Submenu);
            }
        }
    }

    [Fact]
    public void SubmenuStaysOpenWithinHysteresisOnTheWayToTheSubRing()
    {
        // 210 度は開いていなければ隣の「画面を整列」の扇形。
        Assert.Equal(WheelAction.DisplayLayouts, Hit(210, 125).Action);
        Assert.Equal(WheelSubmenu.Thirds, Hit(210, 125, WheelSubmenu.Thirds).Submenu);
        Assert.Equal(WheelSubmenu.Thirds, Hit(180, 154, WheelSubmenu.Thirds).Submenu);
        Assert.Equal(WheelSubmenu.Thirds, Hit(230, 180, WheelSubmenu.Thirds).Submenu);
        Assert.Equal(WheelAction.LeftThird, Hit(230, 180, WheelSubmenu.Thirds).Action);

        Assert.Equal(WheelSubmenu.DisplayLayouts, Hit(220, 125, WheelSubmenu.Thirds).Submenu);
        Assert.Equal(WheelSubmenu.None, Hit(240, 180, WheelSubmenu.Thirds).Submenu);
        Assert.Equal(WheelSubmenu.None, Hit(0, 180, WheelSubmenu.Thirds).Submenu);
        Assert.Equal(WheelSubmenu.None, Hit(180, 60, WheelSubmenu.Thirds).Submenu);
    }

    [Fact]
    public void PointsBeyondTheWheelAreOutside()
    {
        Assert.True(Hit(0, 180).IsOutside);
        Assert.True(Hit(180, 220, WheelSubmenu.Thirds).IsOutside);
    }

    [Theory]
    [InlineData(1.0, 0, 0, 1920, 1040)]
    [InlineData(1.5, -2560, -300, 2560, 1400)]
    [InlineData(2.0, -2160, 0, 2160, 3840)]
    public void ClampedWheelFitsInsideTheWorkArea(double scale, int x, int y, int width, int height)
    {
        var area = new PixelRect(x, y, width, height);
        var extent = WheelLayout.Extent * scale;
        foreach (var cursor in new Vec2[] { new(x, y), new(x + width, y + height) })
        {
            var center = WheelLayout.ClampCenter(cursor, area, scale);

            Assert.True(center.X - extent >= area.X && center.X + extent <= area.Right);
            Assert.True(center.Y - extent >= area.Y && center.Y + extent <= area.Bottom);
            Assert.True(area.Contains(WheelLayout.LabelRect(center, scale)));
        }
    }

    [Fact]
    public void TinyWorkAreaCentersTheWheel()
    {
        var center = WheelLayout.ClampCenter(new(0, 0), new(100, 200, 300, 200), 2);

        Assert.Equal(new Vec2(250, 300), center);
    }

    [Fact]
    public void RatioStepsStopAtBothEnds()
    {
        Assert.Equal(WheelSplitRatio.TwoThirds, WheelLayout.StepRatio(WheelSplitRatio.OneHalf, 120));
        Assert.Equal(WheelSplitRatio.TwoThirds, WheelLayout.StepRatio(WheelSplitRatio.TwoThirds, 120));
        Assert.Equal(WheelSplitRatio.OneThird, WheelLayout.StepRatio(WheelSplitRatio.OneHalf, -120));
        Assert.Equal(WheelSplitRatio.OneThird, WheelLayout.StepRatio(WheelSplitRatio.OneThird, -120));
    }

    [Fact]
    public void OnlyHalvesUseTheRatio()
    {
        Assert.Equal([WheelAction.TopHalf, WheelAction.RightHalf, WheelAction.BottomHalf, WheelAction.LeftHalf],
            Enum.GetValues<WheelAction>().Where(WheelLayout.UsesRatio));
    }

    [Fact]
    public void SectorShapesCoverBothRingsAndTheOpenSubmenu()
    {
        Assert.Equal(16, WheelLayout.Sectors(WheelSubmenu.None).Count);
        Assert.Equal(19, WheelLayout.Sectors(WheelSubmenu.Thirds).Count);
        Assert.Equal(20, WheelLayout.Sectors(WheelSubmenu.DisplayLayouts).Count);
    }
}
