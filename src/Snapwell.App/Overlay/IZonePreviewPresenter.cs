using Snapwell.Core.Geometry;
using Snapwell.Core.Overlay;

namespace Snapwell.App.Overlay;

/// <summary>区画プレビューの描画内容を専用スレッドへ要求する窓口。</summary>
internal interface IZonePreviewPresenter : IDisposable
{
    /// <summary>描画内容は描画側のスレッドで作り、呼び出し元ではテーマの読み取りや描画をしない。</summary>
    void Request(PixelRect workArea, Func<ZonePreviewScene> create);
    void Hide();
}

/// <summary>描画内容を画素にして、既存のオーバーレイへ渡す出力先。</summary>
internal sealed class LayeredZonePreviewPresenter(IOverlayPresenter presenter) : IZonePreviewPresenter
{
    public void Request(PixelRect workArea, Func<ZonePreviewScene> create) =>
        presenter.Request(workArea, () => Paint(create()));

    public void Hide() => presenter.Hide();

    public void Dispose() => presenter.Dispose();

    private static OverlayFrame Paint(ZonePreviewScene scene) => OverlayPainter.Preview(scene.WorkArea, scene.Target,
        scene.Theme, scene.Scale, scene.ShowZoneLines, scene.ShowPredictionLine, scene.Origin,
        scene.PredictionPoint);
}

/// <summary>作ったスレッドだけで描画と待機をする、区画プレビューの表示先。</summary>
internal interface IZonePreviewSurface : IDisposable
{
    /// <summary>描く間に要求が無効になったら、新しく画面へ出さずに戻る。</summary>
    void Show(ZonePreviewScene scene, Func<bool> isCurrent);
    void Hide();
    /// <summary>起床の通知ごとに処理を呼び、処理が false を返すまで待機する。</summary>
    void Run(Func<bool> process);
    /// <summary>ほかのスレッドから呼べる唯一の操作。</summary>
    void Wake();
}

/// <summary>1 回の表示を、途中でやめられる単位に分けた手順。</summary>
internal interface IZonePreviewSteps
{
    void Draw(ZonePreviewScene scene);
    void Present();
    void Place(PixelRect bounds);
    void Commit();
    void Raise();
    void Reveal();
    void Hide();
    /// <summary>もう一度描けば復帰できる失敗なら、描画資源を手放して true を返す。</summary>
    bool TryRecover(Exception exception);
}

/// <summary>
/// 手順の合間ごとに要求の有効性を確かめる。デバイスの作成や描画は停止の待機（250 ms）より長くかかり得るので、
/// 始める前の確認だけでは、閉じた後や再開後に古いウィンドウが最前面へ出る。
/// </summary>
internal static class ZonePreviewSequence
{
    internal static void Show(IZonePreviewSteps steps, ZonePreviewScene scene, Func<bool> isCurrent)
    {
        try
        {
            ShowOnce(steps, scene, isCurrent);
        }
        // 例外フィルターは描画側の finally（EndDraw）より先に走るので、後始末は catch の中で行う。
        catch (Exception exception)
        {
            if (!steps.TryRecover(exception))
            {
                throw;
            }

            // 作り直しは 1 回だけにし、続けて失ったら呼び出し側が別の描画経路へ移る。
            if (isCurrent())
            {
                ShowOnce(steps, scene, isCurrent);
            }
        }
    }

    // 確認と Win32 の呼び出しの間にはロックを持たない。要求する側と停止を描画で待たせないため。
    // その隙に無効になっても、同じスレッドが続けて処理する消去・停止・次の要求が上書きする。
    private static void ShowOnce(IZonePreviewSteps steps, ZonePreviewScene scene, Func<bool> isCurrent)
    {
        steps.Draw(scene);
        if (!isCurrent())
        {
            return;
        }

        steps.Present();
        if (!isCurrent())
        {
            return;
        }

        steps.Place(scene.SurfaceBounds);
        if (!isCurrent())
        {
            // 動かした後に絵を切り替えないと、前の絵が新しい位置に見える。
            steps.Hide();
            return;
        }

        steps.Commit();
        if (!isCurrent())
        {
            return;
        }

        steps.Raise();
        if (isCurrent())
        {
            steps.Reveal();
        }
    }
}
