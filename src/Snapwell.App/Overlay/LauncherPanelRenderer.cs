using Snapwell.Core.Geometry;
using Snapwell.Core.Layout;
using Snapwell.Core.Overlay;

namespace Snapwell.App.Overlay;

/// <summary>専用描画スレッドで文字幅とパネルを確定する。</summary>
internal sealed class LauncherPanelRenderer
{
    [ThreadStatic]
    private static LauncherPanelRenderer? _current;
    private readonly LauncherRasterCache _raster = new();
    private readonly LauncherWindowListRenderer _windows = new();
    private (GridLayout Grid, double Scale, string Target, bool Menu, OverlayTheme Theme, string Presets,
        LauncherWindowListText? Text)? _key;
    private LauncherPanelLayout? _layout;
    private LauncherPanelLayer? _panel;
    private int _panelHeight;
    private (int Width, int Height, double Scale)? _shadowKey;
    private LauncherPanelLayer? _shadow;
    private static readonly LauncherPanelLayer _noShadow = new(new(0, 0, 1, 1), OverlayPainter.Create(1, 1));
    private LauncherPanelLayer? _flatPanel;
    private int _flatPanelHeight;
    private IReadOnlyList<LauncherPanelLayer> _listParts = [];
    private LauncherPanelLayer? _list;

    internal int PanelBuildCount { get; private set; }
    internal int ShadowBuildCount { get; private set; }
    // 終了待ちを打ち切った旧 STA と、再開後の STA は可変キャッシュを共有しない。
    internal static LauncherPanelRenderer Current => _current ??= new();
    internal long RetainedPixelBytes => _raster.RetainedPixelBytes + (_shadow?.Frame.Pixels.LongLength ?? 0) +
        (_flatPanel?.Frame.Pixels.LongLength ?? 0) + (_list?.Frame.Pixels.LongLength ?? 0);

    /// <summary>所有する描画スレッド上で画素と差分の前提を手放す。</summary>
    internal static void ReleaseCurrent()
    {
        if (_current is { } renderer)
        {
            renderer._raster.Clear();
            renderer._windows.Clear();
            renderer._key = null;
            renderer._layout = null;
            renderer._panel = null;
            renderer._shadowKey = null;
            renderer._shadow = null;
            renderer._flatPanel = null;
            renderer._listParts = [];
            renderer._list = null;
            _current = null;
        }
    }

    /// <summary>同じ文字計測を配置と描画に使い、表示した配置を入力側へ渡す。</summary>
    internal static OverlayFrame Paint(ZoneSelection selection, string target, double scale, bool menuOpen,
        OverlayTheme theme, Action<LauncherPanelLayout> publishLayout) =>
        new LauncherPanelRenderer().Render(selection, target, scale, menuOpen, theme, publishLayout);

    /// <summary>描画スレッドで静的パネルを再利用し、選択の差分を描く。</summary>
    internal OverlayFrame Render(ZoneSelection selection, string target, double scale, bool menuOpen,
        OverlayTheme theme, Action<LauncherPanelLayout> publishLayout,
        Func<LauncherPanelLayout, LauncherWindowListLayout>? windowList = null, bool showZoneLines = true,
        IReadOnlyList<string>? presetIds = null, LauncherWindowListText? windowText = null)
    {
        using var text = new GdiOverlayText(scale);
        var drawText = TextDrawer(text, theme, scale);
        var layout = UpdateLayout(selection, target, scale, menuOpen, theme, text, presetIds, windowText);
        var list = windowList?.Invoke(layout);
        var height = BackgroundHeight(layout, list);
        if (_panel is null || height != _panelHeight)
        {
            var background = layout.WithPanelHeight(height);
            var shadowKey = (background.Panel.Width, height, scale);
            if (_shadowKey != shadowKey && height > 0)
            {
                _shadow = OverlayPainter.CreatePanelShadow(background.Panel.Width, height, scale);
                _shadowKey = shadowKey;
                ShadowBuildCount++;
            }

            _panel = OverlayPainter.CreatePanelLayer(selection.WorkArea, background, theme, scale, drawText, _shadow);
            _panelHeight = height;
            PanelBuildCount++;
        }

        var label = OverlayPainter.CreateSelectionLabelLayer(layout, theme, scale, drawText);
        var extra = list is null ? null : _windows.Render(list, theme, scale, text, layout.Panel.Height == 0);
        var frame = _raster.Render(selection, _panel, label, theme, scale, showZoneLines, extra);
        publishLayout(layout);
        return frame;
    }

    /// <summary>
    /// 全面の画素を作らずに、パネル・ウィンドウの一覧・選択ラベルの小さい層だけを描く。
    /// 内容が変わらない層は、前回と同じ参照を返す。影は層に含めず、落とす矩形だけを渡す。
    /// </summary>
    internal LauncherLayers RenderLayers(ZoneSelection selection, string target, double scale, bool menuOpen,
        OverlayTheme theme, Action<LauncherPanelLayout> publishLayout,
        Func<LauncherPanelLayout, LauncherWindowListLayout>? windowList = null,
        IReadOnlyList<string>? presetIds = null, LauncherWindowListText? windowText = null)
    {
        using var text = new GdiOverlayText(scale);
        var drawText = TextDrawer(text, theme, scale);
        var layout = UpdateLayout(selection, target, scale, menuOpen, theme, text, presetIds, windowText);
        var list = windowList?.Invoke(layout);
        var background = layout.WithPanelHeight(BackgroundHeight(layout, list));
        var hasPanel = background.Panel is { Width: > 0, Height: > 0 };
        if (hasPanel && (_flatPanel is null || background.Panel.Height != _flatPanelHeight))
        {
            // 影の余白を含めないよう、パネルと開いた候補だけを囲む範囲に切り詰める。
            var bounds = Union([background.Panel, .. background.Options]);
            _flatPanel = OverlayPainter.CreatePanelLayer(Intersect(bounds, selection.WorkArea), background, theme,
                scale, drawText, _noShadow);
            _flatPanelHeight = background.Panel.Height;
            PanelBuildCount++;
        }

        var label = OverlayPainter.CreateSelectionLabelLayer(layout, theme, scale, drawText);
        var parts = list is null ? [] : _windows.Render(list, theme, scale, text, layout.Panel.Height == 0);
        if (!parts.SequenceEqual(_listParts, ReferenceEqualityComparer.Instance))
        {
            _list = Flatten(parts);
            _listParts = parts;
        }

        publishLayout(layout);
        return new(label, hasPanel ? _flatPanel : null, hasPanel ? background.Panel : null, _list);
    }

    private LauncherPanelLayout UpdateLayout(ZoneSelection selection, string target, double scale, bool menuOpen,
        OverlayTheme theme, GdiOverlayText text, IReadOnlyList<string>? presetIds, LauncherWindowListText? windowText)
    {
        var key = (selection.Grid, scale, target, menuOpen, theme,
            string.Join("|", presetIds ?? LauncherPreset.DefaultIds), windowText);
        if (_key != key)
        {
            _layout = LauncherPanelLayout.Create(selection, scale, target, menuOpen, text.Measure, presetIds);
            _key = key;
            _panel = null;
            _flatPanel = null;
        }

        return _layout!.WithSelection(selection, scale, text.Measure);
    }

    private static int BackgroundHeight(LauncherPanelLayout layout, LauncherWindowListLayout? list) =>
        list is { Panel.Height: > 0 } && layout.Panel.Height > 0
            ? list.Panel.Bottom - layout.Panel.Y : layout.Panel.Height;

    private Action<OverlayFrame, PixelRect, LauncherText> TextDrawer(GdiOverlayText text, OverlayTheme theme,
        double scale)
    {
        var palette = OverlayPalette.For(theme);
        return (surface, area, item) =>
        {
            if (_layout?.Presets.FirstOrDefault(button => button.Bounds == area &&
                LauncherPreset.All[button.Index].KeepSize) is { } keep)
            {
                foreach (var dash in keep.IconDashes)
                {
                    OverlayPainter.DrawRounded(surface, new(dash.X - area.X, dash.Y - area.Y),
                        new(dash.Width, dash.Height), palette.Muted, .5 * scale);
                }
            }

            var color = item.Kind switch
            {
                LauncherTextKind.Muted => palette.Muted,
                LauncherTextKind.Ink => palette.Ink,
                LauncherTextKind.Blue => palette.BlueText,
                _ => palette.Text,
            };
            text.Draw(surface, area, item, color);
        };
    }

    /// <summary>行や見出しに分かれた層を、一度に転送できる一枚へまとめる。</summary>
    private static LauncherPanelLayer? Flatten(IReadOnlyList<LauncherPanelLayer> parts)
    {
        if (parts.Count == 0)
        {
            return null;
        }

        var bounds = Union(parts.Select(part => part.Bounds));
        var frame = OverlayPainter.Create(bounds.Width, bounds.Height);
        foreach (var part in parts)
        {
            OverlayPainter.Composite(frame, part.Frame, part.Bounds.X - bounds.X, part.Bounds.Y - bounds.Y);
        }

        return new(bounds, frame);
    }

    private static PixelRect Union(IEnumerable<PixelRect> rects) => rects.Aggregate((a, b) =>
    {
        var (x, y) = (Math.Min(a.X, b.X), Math.Min(a.Y, b.Y));
        return new(x, y, Math.Max(a.Right, b.Right) - x, Math.Max(a.Bottom, b.Bottom) - y);
    });

    private static PixelRect Intersect(PixelRect a, PixelRect b)
    {
        var (x, y) = (Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        return new(x, y, Math.Max(0, Math.Min(a.Right, b.Right) - x), Math.Max(0, Math.Min(a.Bottom, b.Bottom) - y));
    }
}
