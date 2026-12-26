using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Snapwell.Core.Commands;
using Snapwell.Core.Localization;
using Snapwell.Core.Settings;
using Snapwell.Core.Wheel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Snapwell.Settings.Pages;

/// <summary>スナップホイールの開き方と、区画に割り当てる操作を編集する。</summary>
public sealed partial class WheelPage : Page
{
    // 図の拡大率。外リングの端が Canvas に収まる値。
    private const double DiagramScale = 1.17;
    private const double DiagramCenter = 180;
    private const double GapDegrees = 3.4;
    private const double LabelBoxWidth = 54;
    private const double LabelBoxHeight = 36;
    // ドラッグと見なすポインターの移動量 (DIP)。これ未満はクリックにする。
    private const double DragThreshold = 4;
    // 右の列にチップを 2 列並べられる下限。これより狭いと図の下へ回す。
    private const double TwoColumnWidth = 620;

    private static readonly string[] _categories = ["Arrange", "Adjust", "Screen", "Misc"];

    private readonly SettingsSession _session;
    // 0 から 7 が内リング、8 から 15 が外リング。それぞれ上 (12 時) から時計回り。
    private readonly ShapePath[] _sectors = new ShapePath[2 * WheelLayout.SlotCount];
    private readonly TextBlock[] _labels = new TextBlock[2 * WheelLayout.SlotCount];
    private readonly Button[] _tabs = new Button[4];
    // 画面に載る前は Parent が引けないので、ボタンを包む枠も持っておく。
    private readonly Dictionary<WheelAction, (Button Chip, Border Cell)> _chips = [];
    private int _selected = WheelLayout.SlotCount;
    private int _category;
    private int _dropTarget = -1;
    // ドラッグ中の中身。DragOver は同期で判定するので、DataPackage を読まずにここを見る。
    private int? _dragSlot;
    private WheelAction? _dragAction;
    private Point? _pressed;
    private bool _refreshing;

    /// <summary>既存の設定セッションへ変更を渡す。</summary>
    public WheelPage(SettingsSession session)
    {
        _session = session;
        InitializeComponent();
        InitializePreview();
        BuildDiagram();
        BuildTabs();
        BuildChips();
        for (var i = 0; i < _sectors.Length; i++)
        {
            SlotBox.Items.Add(SlotName(i));
        }

        // 保存時に新しい版が見つかって読み取り専用になっても、表示を設定に合わせる。
        Loaded += (_, _) =>
        {
            _session.Changed += Session_Changed;
            Session_Changed(this, EventArgs.Empty);
        };
        Unloaded += (_, _) =>
        {
            _session.Changed -= Session_Changed;
            CancelPreview();
        };
        Refresh();
    }

    private static bool IsParent(WheelAction action) =>
        action is WheelAction.Thirds or WheelAction.DisplayLayouts;

    private static string SlotName(int slot) => UiText.Current.Format(
        slot < WheelLayout.SlotCount ? "Wheel.Slot.Inner" : "Wheel.Slot.Outer",
        ("position", UiText.Current.Get($"Wheel.Position.{slot % WheelLayout.SlotCount}")));

    private static int CategoryOf(WheelAction action) => action switch
    {
        WheelAction.LeftHalf or WheelAction.RightHalf or WheelAction.TopHalf or WheelAction.BottomHalf or
            WheelAction.TopLeftQuarter or WheelAction.TopRightQuarter or WheelAction.BottomLeftQuarter or
            WheelAction.BottomRightQuarter or WheelAction.LeftThird or WheelAction.CenterThird or
            WheelAction.RightThird or WheelAction.LeftTwoThirds or WheelAction.RightTwoThirds or
            WheelAction.Center or WheelAction.CenterKeepSize or WheelAction.Fill => 0,
        WheelAction.GrowUniform or WheelAction.ShrinkUniform or WheelAction.Restore or
            WheelAction.SnapAdjacentLeft or WheelAction.SnapAdjacentRight or WheelAction.SnapAdjacentUp or
            WheelAction.SnapAdjacentDown => 1,
        WheelAction.NextMonitor or WheelAction.PreviousMonitor or WheelAction.Thirds or
            WheelAction.DisplayLayouts or WheelAction.ArrangeColumns or WheelAction.ArrangeRows or
            WheelAction.ArrangeGrid or WheelAction.ArrangeMainAndStack or WheelAction.ArrangeAllMonitors => 2,
        _ => 3,
    };

    private void Session_Changed(object? sender, EventArgs e) => Refresh();

    private Style PageStyle(string key) => (Style)Resources[key];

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

            var sector = new ShapePath
            {
                Data = Sector(inside, outside, middle - half, middle + half),
                CanDrag = true,
                AllowDrop = true,
            };
            sector.Tapped += (_, _) =>
            {
                CancelPreview();
                SelectSlot(slot);
            };
            // プレビューは区画のラベルの枠を基準に置く。
            sector.PointerEntered += (_, _) => SchedulePreview(Slots()[slot], (FrameworkElement)_labels[slot].Parent);
            sector.PointerExited += (_, _) => CancelPreview();
            sector.DragStarting += (_, e) =>
            {
                CancelPreview();
                _dragSlot = slot;
                e.Data.SetText($"slot:{slot}");
                e.Data.RequestedOperation = DataPackageOperation.Copy;
            };
            sector.DropCompleted += (_, _) => EndDrag();
            sector.DragOver += (_, e) => Slot_DragOver(slot, e);
            sector.DragLeave += (_, _) => SetDropTarget(-1);
            sector.Drop += (_, e) => Slot_Drop(slot, e);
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

    private void BuildTabs()
    {
        for (var i = 0; i < _tabs.Length; i++)
        {
            var category = i;
            var tab = PlainButton(new Border
            {
                Child = new TextBlock
                {
                    Text = UiText.Current.Get($"Wheel.Category.{_categories[i]}"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
            });
            tab.Click += (_, _) =>
            {
                _category = category;
                BuildChips();
                Refresh();
            };
            _tabs[i] = tab;
            Tabs.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            Grid.SetColumn(tab, i);
            Tabs.Children.Add(tab);
        }
    }

    // 余白と枠を持たないボタン。見た目は中の Border が持つ。
    private static Button PlainButton(Border face) => new()
    {
        Content = face,
        Padding = new(0),
        BorderThickness = new(0),
        CornerRadius = new(8),
        MinWidth = 0,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };

    private void BuildChips()
    {
        _chips.Clear();
        Chips.Children.Clear();
        Chips.ColumnDefinitions.Clear();
        Chips.RowDefinitions.Clear();
        Chips.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Chips.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        WheelAction[] actions = [.. WheelLayout.AssignableActions.Where(action => CategoryOf(action) == _category)];
        for (var i = 0; i < actions.Length; i++)
        {
            if (i % 2 == 0)
            {
                Chips.RowDefinitions.Add(new() { Height = GridLength.Auto });
            }

            var chip = Chip(actions[i]);
            // 無効のボタンはツールチップを出さないため、外側の枠に理由を持たせる。
            var cell = new Border { Child = chip, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            _chips[actions[i]] = (chip, cell);
            Grid.SetColumn(cell, i % 2);
            Grid.SetRow(cell, i / 2);
            Chips.Children.Add(cell);
        }
    }

    private Button Chip(WheelAction action)
    {
        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var text = new TextBlock { Text = UiText.Current.Get(WheelLayout.TextKey(action)) };
        Grid.SetColumn(text, 1);
        content.Children.Add(Icon(action));
        content.Children.Add(text);

        var face = new Border { Child = content, Style = PageStyle("ChipStyle") };
        var chip = PlainButton(face);
        AutomationProperties.SetName(chip, text.Text);
        chip.Click += (_, _) =>
        {
            CancelPreview();
            Assign(_selected, action);
        };
        chip.PointerEntered += (_, _) =>
        {
            if (Slots()[_selected] != action)
            {
                face.Style = PageStyle("ChipHoverStyle");
            }

            SchedulePreview(action, chip);
        };
        chip.PointerExited += (_, _) =>
        {
            face.Style = PageStyle(Slots()[_selected] == action ? "ChipSelectedStyle" : "ChipStyle");
            CancelPreview();
        };
        // Button はポインターを捕まえて CanDrag の開始を妨げるため、移動量を見て自分でドラッグを始める (実機未確認)。
        chip.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            CancelPreview();
            _pressed = e.GetCurrentPoint(chip).Position;
        }), true);
        chip.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => _pressed = null), true);
        chip.AddHandler(PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            var point = e.GetCurrentPoint(chip);
            if (_pressed is { } from && point.Properties.IsLeftButtonPressed &&
                Math.Max(Math.Abs(point.Position.X - from.X), Math.Abs(point.Position.Y - from.Y)) > DragThreshold)
            {
                _pressed = null;
                StartChipDrag(chip, action, point);
            }
        }), true);
        chip.DragStarting += (_, e) =>
        {
            e.Data.SetText($"action:{action}");
            e.Data.RequestedOperation = DataPackageOperation.Copy;
        };
        return chip;
    }

    private async void StartChipDrag(Button chip, WheelAction action, PointerPoint point)
    {
        CancelPreview();
        _dragAction = action;
        try
        {
            await chip.StartDragAsync(point);
        }
        catch (COMException)
        {
            // 開始の前にボタンが離された場合など (実機未確認)。割り当てはクリックでもできるので、何もしない。
        }
        finally
        {
            EndDrag();
        }
    }

    private bool CanDrop(int slot)
    {
        if (_session.IsReadOnly)
        {
            return false;
        }

        if (_dragAction is { } action)
        {
            return slot >= WheelLayout.SlotCount || !IsParent(action);
        }

        if (_dragSlot is not { } source || source == slot)
        {
            return false;
        }

        // 入れ替えの両側で、サブメニューの親が内リングへ移らないことを確かめる。
        var slots = Slots();
        return (slot >= WheelLayout.SlotCount || !IsParent(slots[source])) &&
            (source >= WheelLayout.SlotCount || !IsParent(slots[slot]));
    }

    private void Slot_DragOver(int slot, DragEventArgs e)
    {
        var accept = CanDrop(slot);
        e.AcceptedOperation = accept ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.Handled = true;
        SetDropTarget(accept ? slot : -1);
    }

    private void Slot_Drop(int slot, DragEventArgs e)
    {
        e.Handled = true;
        var accept = CanDrop(slot);
        var (action, source) = (_dragAction, _dragSlot);
        EndDrag();
        if (!accept)
        {
            return;
        }

        if (action is { } assigned)
        {
            _selected = slot;
            Assign(slot, assigned);
        }
        else if (source is { } from)
        {
            var slots = Slots();
            (slots[from], slots[slot]) = (slots[slot], slots[from]);
            _selected = slot;
            SaveSlots(slots);
        }
    }

    private void SetDropTarget(int slot)
    {
        if (_dropTarget != slot)
        {
            _dropTarget = slot;
            Refresh();
        }
    }

    private void EndDrag()
    {
        _dragAction = null;
        _dragSlot = null;
        SetDropTarget(-1);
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
                var target = i == _dropTarget;
                var selected = i == _selected && !target;
                var blank = slots[i] == WheelAction.None;
                _sectors[i].Style = PageStyle(target ? "SlotDropStyle"
                    : selected ? "SlotSelectedStyle"
                    : i < WheelLayout.SlotCount ? "SlotInnerStyle" : "SlotOuterStyle");
                _sectors[i].StrokeDashArray = blank && !selected && !target ? [3, 2.5] : null;
                _labels[i].Style = PageStyle(selected ? "SlotLabelSelectedStyle" : "SlotLabelStyle");
                _labels[i].Text = blank ? "—" : UiText.Current.Get(WheelLayout.TextKey(slots[i]));
            }

            SlotBox.SelectedIndex = _selected;
            SlotAction.Text = UiText.Current.Get(WheelLayout.TextKey(slots[_selected]));
            RefreshPalette(slots[_selected]);
        }
        finally { _refreshing = false; }
    }

    private void RefreshPalette(WheelAction current)
    {
        for (var i = 0; i < _tabs.Length; i++)
        {
            var active = i == _category;
            var face = (Border)_tabs[i].Content;
            face.Style = PageStyle(active ? "ChipSelectedStyle" : "ChipStyle");
            ((TextBlock)face.Child).Style = PageStyle(active ? "ChipTextSelectedStyle" : "ChipTextStyle");
            AutomationProperties.SetItemStatus(_tabs[i],
                active ? UiText.Current.Get("Wheel.Palette.Selected") : string.Empty);
        }

        foreach (var (action, (chip, cell)) in _chips)
        {
            var assigned = action == current;
            // サブメニューの親は、サブリングを展開できる外リングにだけ置ける。
            var allowed = _selected >= WheelLayout.SlotCount || !IsParent(action);
            var face = (Border)chip.Content;
            var content = (Grid)face.Child;
            chip.IsEnabled = allowed;
            face.Opacity = allowed ? 1 : 0.4;
            face.Style = PageStyle(assigned ? "ChipSelectedStyle" : "ChipStyle");
            StyleIcon((Canvas)content.Children[0], assigned);
            ((TextBlock)content.Children[1]).Style = PageStyle(assigned ? "ChipTextSelectedStyle" : "ChipTextStyle");
            AutomationProperties.SetItemStatus(chip,
                assigned ? UiText.Current.Get("Wheel.Palette.Selected") : string.Empty);
            // SetToolTip は null を受け付けず例外になるので、外すときは値を消す。
            if (allowed)
            {
                cell.ClearValue(ToolTipService.ToolTipProperty);
            }
            else
            {
                ToolTipService.SetToolTip(cell, UiText.Current.Get("Wheel.Palette.OuterOnly"));
            }
        }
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

    private void Assign(int slot, WheelAction action)
    {
        if (slot < WheelLayout.SlotCount && IsParent(action))
        {
            return;
        }

        var slots = Slots();
        // サブメニューの親は 1 つだけなので、ほかの区画にあれば移す。
        if (IsParent(action))
        {
            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i] == action)
                {
                    slots[i] = WheelAction.None;
                }
            }
        }

        slots[slot] = action;
        SaveSlots(slots);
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
        SaveSlots([.. WheelLayout.DefaultInnerSlots, .. WheelLayout.DefaultOuterSlots]);

    // 変更を検知できるように、保持している配列は書き換えず新しい配列を渡す。
    private void SaveSlots(WheelAction[] slots)
    {
        _session.Update(_session.Current with
        {
            WheelInnerSlots = slots[..WheelLayout.SlotCount],
            WheelOuterSlots = slots[WheelLayout.SlotCount..],
        });
        Refresh();
    }

    // スクロールすると対象がずれるので閉じる。
    private void Scroll_ViewChanging(object? sender, ScrollViewerViewChangingEventArgs e) => CancelPreview();

    private void Editor_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width >= TwoColumnWidth;
        Grid.SetColumn(Palette, wide ? 1 : 0);
        Grid.SetRow(Palette, wide ? 0 : 1);
        Grid.SetColumnSpan(Palette, wide ? 1 : 2);
    }
}
