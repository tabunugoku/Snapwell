namespace Snapwell.Core.Physics;

/// <summary>1 次元の値を、質量・固有振動数・減衰比から決まるばねで目標へ運ぶ。</summary>
public sealed class ScalarSpring
{
    private const double FixedStep = 1.0 / 240;
    private const double MaximumFrame = 1.0 / 30;

    private readonly double _mass;
    private readonly double _stiffness;
    private readonly double _damping;
    private readonly double _restDistance;
    private readonly double _restSpeed;

    /// <summary>静止と見なす距離と速さは値の単位（px や不透明度）で違うため、呼び出し側が渡す。</summary>
    public ScalarSpring(double mass, double frequency, double dampingRatio, double restDistance, double restSpeed,
        double position = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(mass);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frequency);
        ArgumentOutOfRangeException.ThrowIfNegative(dampingRatio);
        if (!double.IsFinite(mass + frequency + dampingRatio))
        {
            throw new ArgumentOutOfRangeException(nameof(frequency));
        }

        _mass = mass;
        _stiffness = mass * Math.Pow(2 * Math.PI * frequency, 2);
        _damping = 2 * dampingRatio * Math.Sqrt(_stiffness * mass);
        _restDistance = restDistance;
        _restSpeed = restSpeed;
        Position = Target = position;
    }

    /// <summary>現在の値。</summary>
    public double Position { get; private set; }

    /// <summary>現在の速度。単位は値の単位 / 秒。</summary>
    public double Velocity { get; private set; }

    /// <summary>ばねが向かっている値。</summary>
    public double Target { get; private set; }

    /// <summary>目標で静止していると見なせるか。</summary>
    public bool IsSettled => Math.Abs(Velocity) < _restSpeed && Math.Abs(Position - Target) < _restDistance;

    /// <summary>目標を変える。位置と速度を保つので、動いている途中でも勢いがつながる。</summary>
    public void Retarget(double target) => Target = target;

    /// <summary>描画間隔を固定刻みに分割して進め、静止したら目標に合わせて true を返す。</summary>
    public bool Advance(double frameSeconds)
    {
        if (!double.IsFinite(frameSeconds))
        {
            throw new ArgumentOutOfRangeException(nameof(frameSeconds));
        }

        var remaining = Math.Min(frameSeconds, MaximumFrame);
        while (remaining > 0)
        {
            var h = Math.Min(remaining, FixedStep);
            Step(h);
            remaining -= h;
        }

        if (!IsSettled)
        {
            return false;
        }

        Position = Target;
        Velocity = 0;
        return true;
    }

    // 4 次のルンゲ・クッタ。臨界減衰でも数値誤差で行き過ぎにくい。
    private void Step(double h)
    {
        var x = Position;
        var v = Velocity;
        var k1x = v;
        var k1v = Acceleration(x, v);
        var k2x = v + h / 2 * k1v;
        var k2v = Acceleration(x + h / 2 * k1x, v + h / 2 * k1v);
        var k3x = v + h / 2 * k2v;
        var k3v = Acceleration(x + h / 2 * k2x, v + h / 2 * k2v);
        var k4x = v + h * k3v;
        var k4v = Acceleration(x + h * k3x, v + h * k3v);
        Position = x + h / 6 * (k1x + 2 * k2x + 2 * k3x + k4x);
        Velocity = v + h / 6 * (k1v + 2 * k2v + 2 * k3v + k4v);
    }

    private double Acceleration(double x, double v) => (-_stiffness * (x - Target) - _damping * v) / _mass;
}

/// <summary>減衰のない調和振動子で、0 と 1 の間をなめらかに往復する値を作る。</summary>
public sealed class HarmonicPulse
{
    private const double MaximumFrame = 1.0 / 30;

    private readonly double _angularFrequency;

    // 振幅を 1 とした、つり合いの位置からの変位と、角振動数で割った速度。下端で静止した状態から始める。
    private double _displacement = -1;
    private double _scaledVelocity;

    /// <summary>固有振動数（Hz）を指定して作る。</summary>
    public HarmonicPulse(double frequency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frequency);
        if (!double.IsFinite(frequency))
        {
            throw new ArgumentOutOfRangeException(nameof(frequency));
        }

        _angularFrequency = 2 * Math.PI * frequency;
    }

    /// <summary>現在の値。0 から 1。</summary>
    public double Value => Math.Clamp((1 + _displacement) / 2, 0, 1);

    /// <summary>描画間隔の分だけ進める。長い停止のあとで位相が飛ばないよう、1/30 秒に切り詰める。</summary>
    public void Advance(double frameSeconds)
    {
        if (!double.IsFinite(frameSeconds))
        {
            throw new ArgumentOutOfRangeException(nameof(frameSeconds));
        }

        // x'' = -ω²x の状態は位相平面の回転で厳密に進む。数値積分と違って振幅が増減しない。
        var (sin, cos) = Math.SinCos(_angularFrequency * Math.Clamp(frameSeconds, 0, MaximumFrame));
        (_displacement, _scaledVelocity) = (_displacement * cos + _scaledVelocity * sin,
            _scaledVelocity * cos - _displacement * sin);
    }
}
