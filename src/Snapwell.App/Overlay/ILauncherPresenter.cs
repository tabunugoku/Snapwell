using Snapwell.Core.Geometry;
using Snapwell.Core.Overlay;

namespace Snapwell.App.Overlay;

/// <summary>
/// グリッドの上に重ねる小さい画素列。変わらない層は同じ参照を渡し、GPU への転送を省けるようにする。
/// <see cref="ShadowCaster"/> はパネルの影を落とす矩形で、パネルがなければ null。
/// </summary>
internal sealed record LauncherLayers(LauncherPanelLayer Label, LauncherPanelLayer? Panel, PixelRect? ShadowCaster,
    LauncherPanelLayer? WindowList);

/// <summary>GPU で描くランチャー 1 回分の内容。</summary>
internal sealed record LauncherFrame(LauncherScene Scene, LauncherLayers Layers);

/// <summary>
/// 描画の要求。内容は描画側のスレッドで作る。どちらの経路でも同じ要求を描けるよう、GPU 用の内容と
/// 全面の画素の両方の作り方を持つ。<see cref="Presented"/> は実際に表示できたときだけ呼ぶ。
/// </summary>
internal sealed record LauncherRequest(PixelRect WorkArea, Func<LauncherFrame> Create, Func<OverlayFrame> Paint,
    Action Presented);

/// <summary>ランチャーの描画を専用スレッドへ要求し、入力を受け取る窓口。</summary>
internal interface ILauncherPresenter : IDisposable
{
    /// <summary>表示中のランチャーが入力を受け取れるか。描画の経路を移している間も true を返す。</summary>
    bool IsAvailable { get; }
    event Action<OverlayPointer>? Pointer;
    event Action? Faulted;
    /// <summary>
    /// 入力を受け取るウィンドウが入れ替わり、押したままのボタンの解放が届かなくなる。新しいウィンドウからの入力より先に通知する。
    /// </summary>
    event Action? DragInterrupted;
    void Request(LauncherRequest request);
    void Hide();
}

/// <summary>全面の画素を作り、既存のオーバーレイへ渡す出力先。</summary>
internal sealed class LayeredLauncherPresenter(IOverlayPresenter presenter) : ILauncherPresenter
{
    public bool IsAvailable => presenter.IsAvailable;

    public event Action<OverlayPointer>? Pointer
    {
        add => presenter.Pointer += value;
        remove => presenter.Pointer -= value;
    }

    public event Action? Faulted
    {
        add => presenter.Faulted += value;
        remove => presenter.Faulted -= value;
    }

    // 既存の経路が失敗したときはランチャーを閉じるので、ドラッグも一緒に終わる。
    public event Action? DragInterrupted { add { } remove { } }

    public void Request(LauncherRequest request) =>
        presenter.Request(request.WorkArea, request.Paint, request.Presented);

    public void Hide() => presenter.Hide();

    public void Dispose() => presenter.Dispose();
}

/// <summary>作ったスレッドだけで描画と待機をする、ランチャーの表示先。</summary>
internal interface ILauncherSurface : IOverlayLoop, IDisposable
{
    /// <summary>描いた内容が画面に出たら true を返す。出る前に要求が無効になったら、出さずに false を返す。</summary>
    bool Show(LauncherFrame frame, Func<bool> isCurrent);
    void Hide();
}

/// <summary>1 回の表示を、途中でやめられる単位に分けた手順。</summary>
internal interface ILauncherSteps
{
    /// <summary>
    /// 最後に描いた内容がもう画面に出ているか。表示中のスワップチェーンを使い回すときは <see cref="Present"/> だけで、
    /// 切り替えるときは <see cref="Commit"/> で出る。ウィンドウを見せる前は、どちらでも出ない。
    /// </summary>
    bool IsOnScreen { get; }
    void Draw(LauncherFrame frame);
    void Present();
    /// <summary>表示中の絵が、切り替えるまで新しい位置に見えてしまうなら true を返す。</summary>
    bool Place(PixelRect bounds);
    void Commit();
    void Raise();
    void Reveal();
    void Hide();
    /// <summary>もう一度描けば復帰できる失敗なら、描画資源を手放して true を返す。</summary>
    bool TryRecover(Exception exception);
}

/// <summary>
/// 手順の直前ごとに要求の有効性を確かめる。デバイスの作成や描画は停止の待機（250 ms）より長くかかり得るので、
/// 始める前の確認だけでは、閉じた後や再開後に古いランチャーが最前面へ出る。
/// </summary>
internal static class LauncherSequence
{
    /// <summary>
    /// 描いた内容が画面に出たときだけ true を返す。出た後に追い越されたら残りの手順は省くが、見えている内容と
    /// 当たり判定がずれないよう true を返す。
    /// </summary>
    internal static bool Show(ILauncherSteps steps, LauncherFrame frame, Func<bool> isCurrent)
    {
        try
        {
            return ShowOnce(steps, frame, isCurrent);
        }
        // 例外フィルターは描画側の finally（EndDraw）より先に走るので、後始末は catch の中で行う。
        catch (Exception exception)
        {
            if (!steps.TryRecover(exception))
            {
                throw;
            }

            // 作り直しは 1 回だけにし、続けて失ったら呼び出し側が別の描画経路へ移る。
            return isCurrent() && ShowOnce(steps, frame, isCurrent);
        }
    }

    // 確認と Win32 の呼び出しの間にはロックを持たない。要求する側と停止を描画で待たせないため。
    // その隙に無効になっても、同じスレッドが続けて処理する消去・停止・次の要求が上書きする。
    private static bool ShowOnce(ILauncherSteps steps, LauncherFrame frame, Func<bool> isCurrent)
    {
        steps.Draw(frame);
        if (!isCurrent())
        {
            return false;
        }

        steps.Present();
        if (!isCurrent())
        {
            return steps.IsOnScreen;
        }

        var misplaced = steps.Place(frame.Scene.WorkArea);
        if (!isCurrent())
        {
            if (misplaced)
            {
                steps.Hide();
            }

            return steps.IsOnScreen;
        }

        steps.Commit();
        if (!isCurrent())
        {
            return steps.IsOnScreen;
        }

        steps.Raise();
        if (!isCurrent())
        {
            return steps.IsOnScreen;
        }

        steps.Reveal();
        return true;
    }
}
