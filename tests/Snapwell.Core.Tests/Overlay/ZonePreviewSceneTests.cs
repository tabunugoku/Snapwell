using Snapwell.Core.Geometry;
using Snapwell.Core.Overlay;

namespace Snapwell.Core.Tests.Overlay;

/// <summary>GPU で描く区画プレビューの座標・配色・サーフェスの範囲を検証する。</summary>
public sealed class ZonePreviewSceneTests
{
    private static readonly PixelRect _area = new(0, 0, 1920, 1040);
    private static readonly PixelRect _target = new(300, 200, 400, 300);

    /// <summary>配色は画素で描く経路と同じ役割の色を使う。</summary>
    [Theory]
    [InlineData(OverlayTheme.Light)]
    [InlineData(OverlayTheme.Dark)]
    public void ColorsFollowThemePalette(OverlayTheme theme)
    {
        var scene = ZonePreviewScene.Create(_area, _target, theme, origin: new(10, 10));
        var palette = OverlayPalette.For(theme);
        Assert.Equal(palette.ZoneSelected, scene.Zone!.FillColor);
        Assert.Equal(palette.BlueText, scene.Zone.BorderColor);
        Assert.Equal(palette.BlueLine, scene.Prediction!.LineColor);
        Assert.Equal(palette.BlueText, scene.Prediction.PointColor);
    }

    /// <summary>角丸・線幅・破線・予測点・影が拡大率に従い、線幅と点は整数になる。</summary>
    [Theory]
    [InlineData(1.0, 8, 2, 6, 4, 5)]
    [InlineData(1.5, 12, 3, 9, 6, 7.5)]
    [InlineData(2.0, 16, 4, 12, 8, 10)]
    [InlineData(1.25, 10, 3, 7.5, 5, 6.25)]
    [InlineData(0.1, 0.8, 1, 0.6, 1, 0.5)]
    public void DimensionsScaleWithDpi(double scale, double radius, double thickness, double dash, double point,
        double blur)
    {
        var scene = ZonePreviewScene.Create(_area, _target, scale: scale, origin: new(10, 10));
        Assert.Equal(radius, scene.Zone!.CornerRadius, 9);
        Assert.Equal(thickness, scene.LineThickness);
        Assert.Equal(thickness, scene.Zone.BorderThickness);
        Assert.Equal(dash, scene.DashLength, 9);
        Assert.Equal(point, scene.Prediction!.PointRadius);
        Assert.Equal(blur, scene.Zone.Shadow.BlurDeviation, 9);
        Assert.Equal(Math.Round(2 * scale, MidpointRounding.AwayFromZero), scene.Zone.Shadow.OffsetY);
    }

    /// <summary>予測線のない表示では、区画と影の余白だけをサーフェスにする。</summary>
    [Fact]
    public void SurfaceIsTargetWithShadowMargin()
    {
        var scene = ZonePreviewScene.Create(_area, _target);
        Assert.Equal(new PixelRect(285, 185, 430, 332), scene.SurfaceBounds);
        Assert.Equal(new SceneRect(15, 15, 400, 300), scene.Zone!.Bounds);
        Assert.Null(scene.Prediction);
        Assert.False(scene.IsEmpty);
    }

    /// <summary>区画線の設定は枠だけを消し、塗りと予測線を残す。</summary>
    [Fact]
    public void HiddenZoneLinesRemoveOnlyBorder()
    {
        var scene = ZonePreviewScene.Create(_area, _target, showZoneLines: false, origin: new(10, 10));
        Assert.Null(scene.Zone!.BorderColor);
        Assert.NotNull(scene.Prediction);
    }

    /// <summary>枠は区画の内側に収まり、破線の位相を角の外周の長さでつなぐ。</summary>
    [Fact]
    public void BorderSidesStayInsideZoneAndContinueDashPosition()
    {
        var sides = ZonePreviewScene.Create(_area, new(0, 0, 100, 60)).Zone!.GetBorderSides();
        var arc = 4 * Math.PI;
        // 半径 8・線幅 2 なので、線の中心は 1 px 内側を通り、直線は外周の角と同じ所で終わる。
        Assert.Equal(new ZonePreviewBorderSide[]
        {
            new(new(8, 1), new(92, 1), new(99, 8), 0, 84),
            new(new(99, 8), new(99, 52), new(92, 59), 84 + arc, 128 + arc),
            new(new(92, 59), new(8, 59), new(1, 52), 128 + 2 * arc, 212 + 2 * arc),
            new(new(1, 52), new(1, 8), new(8, 1), 212 + 3 * arc, 256 + 3 * arc),
        }, sides);
    }

    /// <summary>線幅より小さい区画でも、枠が区画の外へ出ない。</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 3)]
    [InlineData(6, 40)]
    public void SmallZoneShrinksRadiusAndBorder(int width, int height)
    {
        var zone = ZonePreviewScene.Create(_area, new(10, 10, width, height), scale: 2).Zone!;
        Assert.True(zone.CornerRadius <= Math.Min(width, height) / 2.0);
        Assert.True(zone.BorderThickness <= Math.Min(width, height));
        Assert.True(zone.BorderRadius >= 0);
        Assert.All(zone.GetBorderSides(), side => Assert.True((side.End - side.Start).Length <= height));
    }

    /// <summary>予測線がオフか座標が非有限なら、線を描かず、サーフェスも広げない。</summary>
    [Theory]
    [InlineData(false, 10, 10, 900, 900)]
    [InlineData(true, double.NaN, 10, 900, 900)]
    [InlineData(true, 10, double.PositiveInfinity, 900, 900)]
    [InlineData(true, 10, 10, double.NegativeInfinity, 900)]
    [InlineData(true, 10, 10, 900, double.NaN)]
    public void DisabledOrNonFinitePredictionIsIgnored(bool show, double x, double y, double endX, double endY)
    {
        var scene = ZonePreviewScene.Create(_area, _target, showPredictionLine: show, origin: new(x, y),
            prediction: new(endX, endY));
        Assert.Null(scene.Prediction);
        Assert.Equal(ZonePreviewScene.Create(_area, _target).SurfaceBounds, scene.SurfaceBounds);
    }

    /// <summary>予測点の指定がなければ区画の中央を使い、点の中心だけを整数にそろえる。</summary>
    [Fact]
    public void PredictionDefaultsToTargetCenterAndExtendsSurface()
    {
        var scene = ZonePreviewScene.Create(_area, new(300, 200, 401, 301), origin: new(20.5, 30.25));
        Assert.Equal(19, scene.SurfaceBounds.X);
        Assert.Equal(29, scene.SurfaceBounds.Y);
        Assert.Equal(new Vec2(1.5, 1.25), scene.Prediction!.Start);
        Assert.Equal(new Vec2(481.5, 321.5), scene.Prediction.End);
        Assert.Equal(new Vec2(481, 321), scene.Prediction.PointCenter);
        Assert.True(scene.Prediction.HasLine);
    }

    /// <summary>起点と予測点が同じなら、向きのない線を省いて点だけを描く。</summary>
    [Fact]
    public void ZeroLengthPredictionKeepsOnlyPoint()
    {
        var scene = ZonePreviewScene.Create(_area, new(0, 0, 0, 0), origin: new(60, 50), prediction: new(60, 50));
        Assert.Null(scene.Zone);
        Assert.False(scene.Prediction!.HasLine);
        Assert.Equal(new PixelRect(56, 46, 8, 8), scene.SurfaceBounds);
    }

    /// <summary>負の座標のモニターでも、作業領域に切り詰めた左上を原点にする。</summary>
    [Fact]
    public void NegativeMonitorUsesLocalCoordinatesAndClipsToWorkArea()
    {
        var area = new PixelRect(-2560, -300, 2560, 1400);
        var scene = ZonePreviewScene.Create(area, new(-2560, -300, 1280, 1400), scale: 1.5,
            origin: new(-3000, 100), prediction: new(-100, 200));
        Assert.Equal(new PixelRect(-2560, -300, 2466, 1400), scene.SurfaceBounds);
        Assert.Equal(new SceneRect(0, 0, 1280, 1400), scene.Zone!.Bounds);
        // 切り詰めても線の起点は動かさず、破線の位相を保つ。
        Assert.Equal(new Vec2(-440, 400), scene.Prediction!.Start);
        Assert.Equal(new Vec2(2460, 500), scene.Prediction.End);
    }

    /// <summary>作業領域をまたぐ区画は、元の大きさのままサーフェスの外へはみ出す座標で持つ。</summary>
    [Fact]
    public void PartiallyVisibleTargetKeepsUnclippedZone()
    {
        var scene = ZonePreviewScene.Create(new(-300, -200, 100, 80), new(-320, -190, 80, 60));
        Assert.Equal(new PixelRect(-300, -200, 75, 80), scene.SurfaceBounds);
        Assert.Equal(new SceneRect(-20, 10, 80, 60), scene.Zone!.Bounds);
    }

    /// <summary>作業領域の外の区画は、影だけが届く位置でも空として扱う。</summary>
    [Theory]
    [InlineData(1925, 200, 400, 300)]
    [InlineData(-400, 200, 400, 300)]
    [InlineData(300, 200, 0, 300)]
    public void InvisibleTargetProducesEmptyScene(int x, int y, int width, int height)
    {
        var scene = ZonePreviewScene.Create(_area, new(x, y, width, height));
        Assert.True(scene.IsEmpty);
        Assert.Null(scene.Zone);
        Assert.Equal(0, scene.SurfaceBounds.Height);
    }

    /// <summary>極端に遠い予測点でも桁あふれせず、作業領域に収まる。</summary>
    [Fact]
    public void HugePredictionIsClippedWithoutOverflow()
    {
        var scene = ZonePreviewScene.Create(_area, _target, origin: new(10, 10), prediction: new(1e300, 1e300));
        Assert.True(_area.Contains(scene.SurfaceBounds));
        Assert.Equal(_area.Right, scene.SurfaceBounds.Right);
        Assert.Equal(_area.Bottom, scene.SurfaceBounds.Bottom);
    }

    /// <summary>非有限または正でない拡大率を拒否する。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidScaleThrows(double scale) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ZonePreviewScene.Create(_area, _target, scale: scale));

    /// <summary>元の経路が不透明に描いた画素は、すべてサーフェスの範囲に入る。</summary>
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void SurfaceCoversEveryPixelPaintedByOverlayPainter(double scale)
    {
        var area = new PixelRect(-300, -200, 220, 160);
        foreach (var target in new[] { new PixelRect(-280, -180, 60, 50), new PixelRect(-120, -80, 90, 90) })
        {
            Vec2 origin = new(-310.5, -60.25), prediction = new(-130.5, -170.75);
            var scene = ZonePreviewScene.Create(area, target, scale: scale, origin: origin, prediction: prediction);
            var frame = OverlayPainter.Preview(area, target, scale: scale, origin: origin, prediction: prediction);
            for (var index = 0; index < frame.Width * frame.Height; index++)
            {
                if (frame.Pixels[index * 4 + 3] != 0)
                {
                    Assert.True(scene.SurfaceBounds.Contains(new Vec2(area.X + index % frame.Width,
                        area.Y + index / frame.Width)));
                }
            }
        }
    }
}
