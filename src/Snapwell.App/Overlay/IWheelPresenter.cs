using Snapwell.Core.Wheel;

namespace Snapwell.App.Overlay;

/// <summary>スナップホイールの描画を専用スレッドへ要求し、入力を受け取る窓口。</summary>
internal interface IWheelPresenter : IDisposable
{
    /// <summary>表示中のホイールが入力を受け取れるか。</summary>
    bool IsAvailable { get; }
    event Action<OverlayPointer>? Pointer;
    event Action? Faulted;
    void Show(WheelScene scene);
    void Hide();
}

/// <summary>作ったスレッドだけで描画と待機をする、ホイールの表示先。</summary>
internal interface IWheelSurface : IOverlayLoop, IDisposable
{
    void Show(WheelScene scene);
    void Hide();
}
