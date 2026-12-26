using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Snapwell.Core.Layout;
using Snapwell.Core.Localization;
using Snapwell.Core.Overlay;
using Snapwell.Core.Settings;
using Snapwell.Settings.Controls;
using Windows.Foundation;

namespace Snapwell.Settings.Pages;

/// <summary>表示するプリセットと、カタログ順のプレビューを編集する。</summary>
public sealed partial class LauncherPage : Page
{
    private readonly SettingsSession _session;
    private readonly Dictionary<string, CheckBox> _choices = [];
    private readonly Dictionary<string, Border> _borders = [];
    private readonly PresetWrapPanel _preview = new();
    private readonly ActionPreviewPopup _popup;
    private bool _refreshing;

    /// <summary>既存の設定セッションへ変更を渡す。</summary>
    public LauncherPage(SettingsSession session)
    {
        _session = session;
        InitializeComponent();
        _popup = new(Root, () => _session.Current.ReduceMotion);
        Preview.Children.Add(_preview);
        IsEnabled = !session.IsReadOnly;
        foreach (var group in LauncherPreset.All.GroupBy(preset => preset.Group))
        {
            var section = new Grid { ColumnSpacing = 12, Padding = new(0, 8, 0, 0) };
            section.ColumnDefinitions.Add(new() { Width = new(110) });
            section.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            section.Children.Add(new TextBlock
            {
                Text = group.Key,
                Style = (Style)Application.Current.Resources["SnapwellHintTextStyle"],
            });
            var options = new PresetWrapPanel();
            Grid.SetColumn(options, 1);
            foreach (var preset in group)
            {
                var choice = new CheckBox
                {
                    Content = ContentFor(preset),
                    Tag = preset.Id,
                    Style = (Style)Resources["PresetOptionCheckBoxStyle"],
                };
                AutomationProperties.SetName(choice, preset.Name);
                choice.Checked += Choice_Changed;
                choice.Unchecked += Choice_Changed;
                _choices.Add(preset.Id, choice);
                var border = new Border { Child = choice, Style = (Style)Resources["PresetOptionBorder"] };
                _borders.Add(preset.Id, border);
                _popup.Attach(border, () => Scene(preset));
                options.Children.Add(border);
            }

            section.Children.Add(options);
            Groups.Children.Add(section);
        }

        // 保存時に新しい版が見つかって読み取り専用になっても、表示を設定に合わせる。
        Loaded += (_, _) =>
        {
            _session.Changed += Session_Changed;
            Session_Changed(this, EventArgs.Empty);
        };
        Unloaded += (_, _) => _session.Changed -= Session_Changed;
        Refresh();
    }

    private void Session_Changed(object? sender, EventArgs e)
    {
        IsEnabled = !_session.IsReadOnly;
        Refresh();
    }

    private static StackPanel ContentFor(LauncherPreset preset)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        // ThemeResource は XAML の式として保持し、開いたままのテーマ変更にも追従する。
        var fill = preset.KeepSize
            ? "Fill='Transparent' Stroke='{ThemeResource SnapwellMutedBrush}' StrokeDashArray='1.5,1'"
            : "Fill='{ThemeResource SnapwellMutedBrush}'";
        var icon = (Canvas)Microsoft.UI.Xaml.Markup.XamlReader.Load(FormattableString.Invariant($$"""
            <Canvas xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Width="18" Height="12">
                <Rectangle Canvas.Left="0.5" Canvas.Top="0.5" Width="17" Height="11" RadiusX="1.5" RadiusY="1.5"
                           Stroke="{ThemeResource SnapwellMutedBrush}" StrokeThickness="1" />
                <Rectangle Canvas.Left="{{1.5 + preset.X0 * 15}}" Canvas.Top="{{1.5 + preset.Y0 * 9}}"
                           Width="{{(preset.X1 - preset.X0) * 15}}" Height="{{(preset.Y1 - preset.Y0) * 9}}"
                           RadiusX="0.5" RadiusY="0.5" {{fill}} />
            </Canvas>
            """));
        icon.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = preset.Name });
        return content;
    }

    // サイズ維持は大きさを変えずに中央へ、ほかはプリセットの割合の位置へ動かす。
    private static PreviewScene Scene(LauncherPreset preset)
    {
        var from = preset.KeepSize || preset.Id == "center" ? PreviewScene.Small : PreviewScene.Home;
        var to = preset.KeepSize
            ? PreviewScene.Middle
            : new Rect(preset.X0, preset.Y0, preset.X1 - preset.X0, preset.Y1 - preset.Y0);
        return new(preset.Name, [new(from, to, true)]);
    }

    private void Scroll_ViewChanging(object? sender, ScrollViewerViewChangingEventArgs e) => _popup.Cancel();

    private void Refresh(bool updateChoices = true)
    {
        _refreshing = true;
        try
        {
            var ids = _session.Current.LauncherPresets;
            foreach (var (id, choice) in _choices)
            {
                if (updateChoices)
                {
                    choice.IsChecked = ids.Contains(id);
                }
                _borders[id].Style = (Style)Resources[
                    choice.IsChecked == true ? "PresetOptionSelectedBorder" : "PresetOptionBorder"];
            }
            Count.Text = UiText.Current.Plural("Launcher.Showing", ids.Length, ("total", LauncherPreset.All.Count));
            _preview.Children.Clear();
            foreach (var preset in LauncherPreset.All.Where(preset => ids.Contains(preset.Id)))
            {
                // 無効のボタンはポインターの通知を出さないため、外側の枠でホバーを受ける。
                var cell = new Border
                {
                    Child = new Button
                    {
                        Content = ContentFor(preset),
                        Style = (Style)Application.Current.Resources["SnapwellButtonStyle"],
                        Padding = new(8, 4, 8, 4),
                        FontSize = 12,
                        IsEnabled = preset.KeepSize || preset.RangeFor(GridPlan.EightByEight) is not null,
                    },
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    Margin = new(0, 0, 6, 6),
                };
                _popup.Attach(cell, () => Scene(preset));
                _preview.Children.Add(cell);
            }

            EmptyHint.Visibility = ids.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _refreshing = false; }
    }

    private void SetPresets(IEnumerable<string> ids, bool updateChoices = true)
    {
        _session.Update(_session.Current with { LauncherPresets = LauncherPreset.NormalizeIds(ids) });
        Refresh(updateChoices);
    }

    private void Choice_Changed(object sender, RoutedEventArgs e)
    {
        if (!_refreshing)
        {
            // Checked / Unchecked の処理中に、コントロール自身の状態を書き戻さない。
            SetPresets(_choices.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key), false);
        }
    }

    private void All_Click(object sender, RoutedEventArgs e) => SetPresets(LauncherPreset.All.Select(preset => preset.Id));
    private void None_Click(object sender, RoutedEventArgs e) => SetPresets([]);
    private void Default_Click(object sender, RoutedEventArgs e) => SetPresets(LauncherPreset.DefaultIds);
}

/// <summary>モックアップの flex-wrap と同じく、項目ごとの幅で折り返す。</summary>
internal sealed partial class PresetWrapPanel : Panel
{
    /// <summary>幅をそろえずに各項目を測り、行の高さを合計する。</summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) { child.Measure(new(availableSize.Width, double.PositiveInfinity)); }
        return ArrangeItems(availableSize.Width, false);
    }

    /// <summary>測定した項目を左から並べ、幅を超える直前で折り返す。</summary>
    protected override Size ArrangeOverride(Size finalSize)
    {
        ArrangeItems(finalSize.Width, true);
        return finalSize;
    }

    private Size ArrangeItems(double width, bool arrange)
    {
        double x = 0, y = 0, rowHeight = 0, usedWidth = 0;
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width)
            {
                y += rowHeight;
                x = 0;
                rowHeight = 0;
            }

            if (arrange) { child.Arrange(new(x, y, size.Width, size.Height)); }
            x += size.Width;
            usedWidth = Math.Max(usedWidth, x);
            rowHeight = Math.Max(rowHeight, size.Height);
        }

        return new(usedWidth, y + rowHeight);
    }
}
