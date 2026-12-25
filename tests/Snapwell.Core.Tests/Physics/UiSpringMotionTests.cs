using Snapwell.Core.Physics;

namespace Snapwell.Core.Tests.Physics;

/// <summary>画面の装飾を動かす 1 次元のばねと、往復する調和振動を検証する。</summary>
public sealed class UiSpringMotionTests
{
    private const double Frame = 1.0 / 60;
    private const double Frequency = 4;

    private static ScalarSpring Spring(double position, double dampingRatio = 1, double mass = 1) =>
        new(mass, Frequency, dampingRatio, restDistance: 0.001, restSpeed: 0.01, position);

    private static int AdvanceUntilSettled(ScalarSpring spring, double seconds = Frame)
    {
        var frames = 0;
        while (!spring.Advance(seconds))
        {
            Assert.True(++frames < 1000, "静止しない。");
        }

        return frames;
    }

    /// <summary>作った直後は、与えた位置が目標で静止している。</summary>
    [Fact]
    public void StartsAtRestOnTheGivenPosition()
    {
        var spring = Spring(5);

        Assert.True(spring.IsSettled);
        Assert.Equal(5, spring.Position);
        Assert.Equal(5, spring.Target);
        Assert.Equal(0, spring.Velocity);
    }

    /// <summary>目標へ収束し、静止したら目標に一致して速度が 0 になる。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0.6)]
    [InlineData(1.4)]
    public void ConvergesToTheTarget(double dampingRatio)
    {
        var spring = Spring(0, dampingRatio);
        spring.Retarget(1);
        Assert.False(spring.IsSettled);

        AdvanceUntilSettled(spring);

        Assert.True(spring.IsSettled);
        Assert.Equal(1, spring.Position);
        Assert.Equal(0, spring.Velocity);
    }

    /// <summary>臨界減衰以上は、静止した状態から動かすと目標を行き過ぎない。</summary>
    [Theory]
    [InlineData(1, 0, 1)]
    [InlineData(1, -400, 0)]
    [InlineData(1.5, 1, 0)]
    public void CriticallyDampedSpringDoesNotOvershoot(double dampingRatio, double from, double to)
    {
        var spring = Spring(from, dampingRatio);
        spring.Retarget(to);
        var low = Math.Min(from, to);
        var high = Math.Max(from, to);

        for (var i = 0; i < 600; i++)
        {
            spring.Advance(Frame);
            Assert.InRange(spring.Position, low - 1e-9, high + 1e-9);
        }

        Assert.Equal(to, spring.Position);
    }

    /// <summary>臨界減衰の動きは解析解 (1 + ωt)e^(-ωt) と一致し、質量には依らない。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void FollowsTheCriticallyDampedSolution(double mass)
    {
        var spring = Spring(1, mass: mass);
        spring.Retarget(0);
        for (var i = 0; i < 6; i++)
        {
            spring.Advance(Frame);
        }

        var phase = 2 * Math.PI * Frequency * 6 * Frame;
        Assert.Equal((1 + phase) * Math.Exp(-phase), spring.Position, 5);
    }

    /// <summary>大きな経過時間は 1/30 秒に切り詰め、発散せず、続ければ静止する。</summary>
    [Fact]
    public void LargeFrameIsClippedAndStaysStable()
    {
        var spring = Spring(0);
        var reference = Spring(0);
        spring.Retarget(1);
        reference.Retarget(1);

        spring.Advance(10);
        reference.Advance(1.0 / 30);
        Assert.Equal(reference.Position, spring.Position);
        Assert.InRange(spring.Position, 0, 1);

        AdvanceUntilSettled(spring, 10);
        Assert.Equal(1, spring.Position);
    }

    /// <summary>動いている途中で目標を変えても、位置と速度を引き継ぐ。</summary>
    [Fact]
    public void RetargetKeepsPositionAndVelocity()
    {
        var spring = Spring(0);
        spring.Retarget(1);
        spring.Advance(Frame);
        spring.Advance(Frame);
        var position = spring.Position;
        var velocity = spring.Velocity;
        Assert.True(velocity > 0);

        spring.Retarget(0);

        Assert.Equal(position, spring.Position);
        Assert.Equal(velocity, spring.Velocity);
        // 勢いが残るので、直後はまだ元の向きへ進む。
        spring.Advance(1.0 / 240);
        Assert.True(spring.Position > position);
        AdvanceUntilSettled(spring);
        Assert.Equal(0, spring.Position);
    }

    /// <summary>有限でない経過時間は拒否し、負の経過時間では動かさない。</summary>
    [Fact]
    public void RejectsNonFiniteTimeAndIgnoresNegativeTime()
    {
        var spring = Spring(0);
        spring.Retarget(1);

        Assert.Throws<ArgumentOutOfRangeException>(() => spring.Advance(double.NaN));
        Assert.False(spring.Advance(-1));
        Assert.Equal(0, spring.Position);
    }

    /// <summary>物理量が正でなければ作れない。</summary>
    [Theory]
    [InlineData(0, 4, 1)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 4, -0.1)]
    [InlineData(1, double.NaN, 1)]
    public void RejectsInvalidParameters(double mass, double frequency, double dampingRatio) =>
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ScalarSpring(mass, frequency, dampingRatio, 0.001, 0.01));

    /// <summary>パルスは 0 から始まり、半周期で 1、1 周期で 0 に戻る。</summary>
    [Fact]
    public void PulseGoesUpAndDownAtItsFrequency()
    {
        const double frequency = 1;
        var pulse = new HarmonicPulse(frequency);
        Assert.Equal(0, pulse.Value);

        for (var i = 0; i < 30; i++)
        {
            pulse.Advance(Frame);
        }

        Assert.Equal(1, pulse.Value, 9);
        for (var i = 0; i < 30; i++)
        {
            pulse.Advance(Frame);
        }

        Assert.Equal(0, pulse.Value, 9);
    }

    /// <summary>長く回しても 0 と 1 の間に収まり、なめらかに往復し続ける。</summary>
    [Fact]
    public void PulseStaysInRangeAndMovesSmoothly()
    {
        var pulse = new HarmonicPulse(1.5);
        // 値の変化は、最大でも半振幅 × 角振動数 × 経過時間。
        var limit = 0.5 * 2 * Math.PI * 1.5 * Frame + 1e-9;
        var previous = pulse.Value;
        var peak = 0.0;
        var trough = 1.0;
        for (var i = 0; i < 100_000; i++)
        {
            pulse.Advance(Frame);
            Assert.InRange(pulse.Value, 0, 1);
            Assert.InRange(Math.Abs(pulse.Value - previous), 0, limit);
            previous = pulse.Value;
            if (i >= 99_000)
            {
                peak = Math.Max(peak, pulse.Value);
                trough = Math.Min(trough, pulse.Value);
            }
        }

        // 振幅が減りも増えもしない。
        Assert.True(peak > 0.99);
        Assert.True(trough < 0.01);
    }

    /// <summary>大きな経過時間は 1/30 秒に切り詰め、負の経過時間では動かさない。</summary>
    [Fact]
    public void PulseClipsLargeFramesAndIgnoresNegativeTime()
    {
        var pulse = new HarmonicPulse(1);
        var reference = new HarmonicPulse(1);
        pulse.Advance(10);
        reference.Advance(1.0 / 30);
        Assert.Equal(reference.Value, pulse.Value);

        pulse.Advance(-1);
        Assert.Equal(reference.Value, pulse.Value);
        Assert.Throws<ArgumentOutOfRangeException>(() => pulse.Advance(double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HarmonicPulse(0));
    }
}
