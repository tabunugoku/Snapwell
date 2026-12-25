using System.Drawing;
using System.Numerics;

namespace DCompOverlaySpike;

/// <summary>物理ピクセルの矩形。中心と寸法で持ち、四つの値を同じばねで動かす。</summary>
internal readonly record struct Zone(Vector2 Center, Vector2 Size)
{
    /// <summary>四辺の座標から作る。</summary>
    public static Zone FromEdges(float left, float top, float right, float bottom) =>
        new(new((left + right) / 2, (top + bottom) / 2), new(right - left, bottom - top));
}

/// <summary>二つの区画のあいだを、質量・剛性・減衰のばねで往復する区画プレビュー。</summary>
internal sealed class SpringScene
{
    private const double Mass = 1;
    private const double Frequency = 2.2;
    private const double DampingRatio = 0.72;
    private const double SubstepSeconds = 1.0 / 1000;
    private static readonly double _stiffness = Mass * Math.Pow(2 * Math.PI * Frequency, 2);
    private static readonly double _damping = 2 * DampingRatio * Math.Sqrt(_stiffness * Mass);

    private readonly Zone[] _zones;
    private Zone _current;
    private Vector2 _velocity;
    private Vector2 _sizeVelocity;
    private int _target = 1;
    private double _pending;

    /// <summary>指定した領域の長い辺を二つに分け、間隔を空けて区画にする。</summary>
    public SpringScene(Rectangle area, float scale)
    {
        Region = area;
        Scale = scale;
        var gap = 16 * scale;
        var (width, height) = ((float)area.Width, (float)area.Height);
        // 二つ目の区画を少し小さくし、寸法の変化で影の作り直しが毎フレーム起きる重い条件にする。
        _zones = area.Width >= area.Height
            ? [Zone.FromEdges(gap, gap, (width - gap) / 2, height - gap),
                Zone.FromEdges((width + gap) / 2, 2 * gap, width - gap, height - 2 * gap)]
            : [Zone.FromEdges(gap, gap, width - gap, (height - gap) / 2),
                Zone.FromEdges(2 * gap, (height + gap) / 2, width - 2 * gap, height - gap)];
        _current = _zones[0];
    }

    /// <summary>ウィンドウを置く画面上の矩形（物理ピクセル）。</summary>
    public Rectangle Region { get; }

    /// <summary>96 DPI を 1 とする拡大率。</summary>
    public float Scale { get; }

    /// <summary>描く区画。座標は <see cref="Region"/> の左上が原点。</summary>
    public Zone Current => _current;

    /// <summary>予測点（吸い込まれる先の中心）。</summary>
    public Vector2 Prediction => _zones[_target].Center;

    /// <summary>実測した経過時間だけ、半陰的オイラーで進める。</summary>
    public void Advance(double seconds)
    {
        // スリープ復帰などの長い空白を一度に積分しない。
        _pending += Math.Min(seconds, 0.1);
        while (_pending >= SubstepSeconds)
        {
            _pending -= SubstepSeconds;
            Step((float)SubstepSeconds);
        }

        // 時間ではなく、ばねが止まったことで次の目標へ切り替える。
        var target = _zones[_target];
        if (Vector2.Distance(_current.Center, target.Center) < 0.5f && _velocity.Length() < 2 &&
            Vector2.Distance(_current.Size, target.Size) < 0.5f && _sizeVelocity.Length() < 2)
        {
            _target = 1 - _target;
        }
    }

    private void Step(float dt)
    {
        var (k, c, m) = ((float)_stiffness, (float)_damping, (float)Mass);
        var target = _zones[_target];
        _velocity += (k * (target.Center - _current.Center) - c * _velocity) / m * dt;
        _sizeVelocity += (k * (target.Size - _current.Size) - c * _sizeVelocity) / m * dt;
        _current = new(_current.Center + _velocity * dt, _current.Size + _sizeVelocity * dt);
    }
}
