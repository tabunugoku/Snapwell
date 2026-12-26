using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Snapwell.Core.Commands;
using Snapwell.Core.Localization;
using Snapwell.Core.Settings;
using Snapwell.Core.Wheel;
using Windows.Foundation;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Snapwell.Settings.Pages;

/// <summary>スナップホイールの開き方と、区画に割り当てる操作を編集する。</summary>
public sealed partial class WheelPage : Page
{
    // 図の拡大率。外リングの端が Canvas に収まる値。
    private const double DiagramScale = 1.35;
    private const double DiagramCenter = 210;
    private const double GapDegrees = 3.4;
    private const double LabelBoxWidth = 62;
    private const double LabelBoxHeight = 44;

    private readonly SettingsSession _session;
    // 0 から 7 が内リング、8 から 15 が外リング。それぞれ上 (12 時) から時計回り。
    private readonly ShapePath[] _sectors = new ShapePath[2 * WheelLayout.SlotCount];
    private readonly TextBlock[] _labels = new TextBlock[2 * WheelLayout.SlotCount];
    private WheelAction[] _actions = [];
    private int _selected = WheelLayout.SlotCount;
    private bool _refreshing;

    /// <summary>既存の設定セッションへ変更を渡す。</summary>
    public WheelPage(SettingsSession session)
    {
        _session = session;
        InitializeComponent();
        BuildDiagram();
        for (var i = 0; i < _sectors.Length; i++)
        {
            var position = UiText.Current.Get($"Wheel.Position.{i % WheelLayout.SlotCount}");
            SlotBox.Items.Add(i < WheelLayout.SlotCount
                ? UiText.Current.Format("Wheel.Slot.Inner", ("position", position))
                : UiText.Current.Format("Wheel.Slot.Outer", ("position", position)));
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

    private void Session_Changed(object? sender, EventArgs e) => Refresh();

    private void BuildDiagram()
    {
        for (var i = 0; i < _sectors.Length; i++)
        {
            var slot = i;
            var outer = i >= WheelLayout.SlotCount;
            var inside = (outer ? WheelLayout.OuterStart : WheelLayout.InnerStart) * DiagramScale;
            var outside = (outer ? WheelLayout.OuterEnd : WheelLayout.InnerEnd) * DiagramScale;
            var middle = -90 + i % WheelLayout.SlotCount * 360.0 / WheelLayout.SlotCount;
            var half = 180.0 / WheelLayout.SlotCount - GapDegrees / 2;

            var sector = new ShapePath { Data = Sector(inside, outside, middle - half, middle + half) };
            sector.Tapped += (_, _) => SelectSlot(slot);
            _sectors[i] = sector;
            Diagram.Children.Add(sector);

            var label = new TextBlock();
            var at = Polar((inside + outside) / 2, middle);
            var box = new Grid { Width = LabelBoxWidth, Height = LabelBoxHeight, IsHitTestVisible = false };
            box.Children.Add(label);
            Canvas.SetLeft(box, at.X - LabelBoxWidth / 2);
            Canvas.SetTop(box, at.Y - LabelBoxHeight / 2);
            Canvas.SetZIndex(box, 1);
            _labels[i] = label;
            Diagram.Children.Add(box);
        }
    }

    private static Point Polar(double radius, double degrees) => new(
        DiagramCenter + radius * Math.Cos(degrees * Math.PI / 180),
        DiagramCenter + radius * Math.Sin(degrees * Math.PI / 180));

    private static PathGeometry Sector(double inside, double outside, double from, double to)
    {
        var figure = new PathFigure { StartPoint = Polar(outside, from), IsClosed = true };
        figure.Segments.Add(new ArcSegment
        {
            Point = Polar(outside, to),
            Size = new(outside, outside),
            SweepDirection = SweepDirection.Clockwise,
        });
        figure.Segments.Add(new LineSegment { Point = Polar(inside, to) });
        figure.Segments.Add(new ArcSegment
        {
            Point = Polar(inside, from),
            Size = new(inside, inside),
            SweepDirection = SweepDirection.Counterclockwise,
        });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private WheelAction[] Slots() =>
        [.. _session.Current.WheelInnerSlots, .. _session.Current.WheelOuterSlots];

    private void Refresh()
    {
        _refreshing = true;
        try
        {
            IsEnabled = !_session.IsReadOnly;
            // 項目の並びは WheelMouseTrigger の値の順。
            TriggerBox.SelectedIndex = (int)_session.Current.WheelMouseTrigger;
            HotkeyHint.Text = _session.Current.Hotkeys.TryGetValue(WindowCommand.OpenWheel, out var chord)
                ? UiText.Current.Format("Wheel.Hotkey.Assigned", ("chord", HotkeyCatalog.FormatChord(chord)))
                : UiText.Current.Get("Wheel.Hotkey.Unassigned");

            var slots = Slots();
            for (var i = 0; i < _sectors.Length; i++)
            {
                var selected = i == _selected;
                var blank = slots[i] == WheelAction.None;
                _sectors[i].Style = (Style)Resources[selected ? "SlotSelectedStyle"
                    : i < WheelLayout.SlotCount ? "SlotInnerStyle" : "SlotOuterStyle"];
                _sectors[i].StrokeDashArray = blank && !selected ? [3, 2.5] : null;
                _labels[i].Style = (Style)Resources[selected ? "SlotLabelSelectedStyle" : "SlotLabelStyle"];
                _labels[i].Text = blank ? "—" : UiText.Current.Get(WheelLayout.TextKey(slots[i]));
            }

            SlotBox.SelectedIndex = _selected;
            RefreshActions(slots[_selected]);
        }
        finally { _refreshing = false; }
    }

    // サブメニューの親は、サブリングを展開できる外リングにだけ置ける。
    private void RefreshActions(WheelAction current)
    {
        WheelAction[] actions = [.. WheelLayout.AssignableActions.Where(action => _selected >= WheelLayout.SlotCount ||
            action is not (WheelAction.Thirds or WheelAction.DisplayLayouts))];
        if (!actions.SequenceEqual(_actions))
        {
            _actions = actions;
            ActionBox.Items.Clear();
            foreach (var action in actions)
            {
                ActionBox.Items.Add(UiText.Current.Get(WheelLayout.TextKey(action)));
            }
        }

        ActionBox.SelectedIndex = Array.IndexOf(_actions, current);
    }

    private void SelectSlot(int slot)
    {
        _selected = slot;
        Refresh();
    }

    private void Slot_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshing && SlotBox.SelectedIndex >= 0)
        {
            SelectSlot(SlotBox.SelectedIndex);
        }
    }

    private void Action_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || ActionBox.SelectedIndex < 0)
        {
            return;
        }

        var action = _actions[ActionBox.SelectedIndex];
        var slots = Slots();
        // サブメニューの親は 1 つだけなので、ほかの区画にあれば移す。
        if (action is WheelAction.Thirds or WheelAction.DisplayLayouts)
        {
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i] == action)
                {
                    slots[i] = WheelAction.None;
                }
            }
        }

        slots[_selected] = action;
        // 変更を検知できるように、保持している配列は書き換えず新しい配列を渡す。
        Save(slots[..WheelLayout.SlotCount], slots[WheelLayout.SlotCount..]);
    }

    private void Trigger_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshing && TriggerBox.SelectedIndex >= 0)
        {
            var trigger = (WheelMouseTrigger)TriggerBox.SelectedIndex;
            _session.Update(_session.Current with { WheelMouseTrigger = trigger });
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e) =>
        Save([.. WheelLayout.DefaultInnerSlots], [.. WheelLayout.DefaultOuterSlots]);

    private void Save(WheelAction[] inner, WheelAction[] outer)
    {
        _session.Update(_session.Current with { WheelInnerSlots = inner, WheelOuterSlots = outer });
        Refresh();
    }
}
