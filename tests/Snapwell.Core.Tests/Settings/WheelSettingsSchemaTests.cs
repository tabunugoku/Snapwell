using Snapwell.Core.Commands;
using Snapwell.Core.Localization;
using Snapwell.Core.Settings;
using Snapwell.Core.Wheel;

namespace Snapwell.Core.Tests.Settings;

public sealed class WheelSettingsSchemaTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "Snapwell-wheel-" + Guid.NewGuid());
    private string SettingsPath => Path.Combine(_directory, "settings.json");
    private static readonly KeyChordSpec _wheelChord = new(ChordModifiers.Control | ChordModifiers.Alt, 0x45);

    public WheelSettingsSchemaTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private PortableSettings Load(string json)
    {
        File.WriteAllText(SettingsPath, json);
        return SettingsStores.Portable(SettingsPath).Load().Value;
    }

    [Fact]
    public void SchemaThirteenGainsAltTriggerAndTheWheelHotkey()
    {
        var value = Load("""{"SchemaVersion":13,"Hotkeys":{},"WheelMouseTrigger":"Off"}""");

        Assert.Equal(14, value.SchemaVersion);
        Assert.Equal(WheelMouseTrigger.Alt, value.WheelMouseTrigger);
        Assert.Equal(_wheelChord, value.Hotkeys[WindowCommand.OpenWheel]);
        var imported = SettingsTransfer.Apply(new(), SettingsTransfer.Read(SettingsPath, new()));
        Assert.Equal(value.Hotkeys, imported.Hotkeys);
        Assert.Equal(WheelMouseTrigger.Alt, imported.WheelMouseTrigger);
    }

    [Fact]
    public void SchemaThirteenKeepsTheCommandThatAlreadyUsesTheWheelChord()
    {
        var value = Load(
            """{"SchemaVersion":13,"Hotkeys":{"LeftHalf":{"Modifiers":"Control, Alt","VirtualKey":69}}}""");

        Assert.False(value.Hotkeys.ContainsKey(WindowCommand.OpenWheel));
        Assert.Equal(_wheelChord, value.Hotkeys[WindowCommand.LeftHalf]);
    }

    [Fact]
    public void SchemaFourteenKeepsOffAndARemovedWheelHotkey()
    {
        var value = Load("""{"SchemaVersion":14,"Hotkeys":{},"WheelMouseTrigger":"Off"}""");
        var store = SettingsStores.Portable(SettingsPath);
        store.Load();
        store.Save(value);
        var reloaded = SettingsStores.Portable(SettingsPath).Load().Value;

        Assert.Equal(WheelMouseTrigger.Off, reloaded.WheelMouseTrigger);
        Assert.False(reloaded.Hotkeys.ContainsKey(WindowCommand.OpenWheel));
    }

    [Theory]
    [InlineData("\"ctrlalt\"", WheelMouseTrigger.CtrlAlt)]
    [InlineData("3", WheelMouseTrigger.ShiftAlt)]
    [InlineData("0", WheelMouseTrigger.Off)]
    [InlineData("7", WheelMouseTrigger.Alt)]
    [InlineData("\"7\"", WheelMouseTrigger.Alt)]
    [InlineData("\"future\"", WheelMouseTrigger.Alt)]
    [InlineData("{\"a\":1}", WheelMouseTrigger.Alt)]
    [InlineData("true", WheelMouseTrigger.Alt)]
    public void TriggerReadsNamesAndNumbersAndFallsBackToAlt(string json, WheelMouseTrigger expected)
    {
        var value = Load($$"""{"SchemaVersion":14,"Gap":21,"WheelMouseTrigger":{{json}}}""");

        Assert.Equal(expected, value.WheelMouseTrigger);
        Assert.Equal(21, value.Gap);
    }

    [Fact]
    public void NormalizeRoundsAnUndefinedTriggerToAlt() => Assert.Equal(WheelMouseTrigger.Alt,
        SettingsTransfer.Normalize(new() { WheelMouseTrigger = (WheelMouseTrigger)9 }).WheelMouseTrigger);

    // 差分に出ないと、起動方法だけの変更を常駐が再読込せず、取り込みでも選べない。
    [Fact]
    public void ChangingOnlyTheTriggerIsADifferenceThatCanBeAppliedAlone()
    {
        var current = new PortableSettings();
        var imported = current with { WheelMouseTrigger = WheelMouseTrigger.CtrlAlt };

        var difference = Assert.Single(SettingsTransfer.GetDifferences(current, imported));
        Assert.Equal(new SettingsTransferKey(SettingsField.WheelMouseTrigger), difference.Key);
        Assert.NotEqual(difference.CurrentValue, difference.ImportedValue);
        SettingsTransfer.Export(SettingsPath, imported);
        var result = SettingsTransfer.Read(SettingsPath, current);
        Assert.Equal(WheelMouseTrigger.CtrlAlt,
            SettingsTransfer.Apply(current, result, [difference.Key]).WheelMouseTrigger);
        Assert.Equal(WheelMouseTrigger.Alt, SettingsTransfer.Apply(current, result, []).WheelMouseTrigger);
    }

    [Fact]
    public void SlotsRoundTripAsNamesAndSchemaThirteenGainsTheDefaults()
    {
        var migrated = Load("""{"SchemaVersion":13,"Hotkeys":{}}""");
        Assert.Equal(WheelLayout.DefaultInnerSlots, migrated.WheelInnerSlots);
        Assert.Equal(WheelLayout.DefaultOuterSlots, migrated.WheelOuterSlots);

        WheelAction[] outer = [WheelAction.Thirds, WheelAction.None, WheelAction.ToggleTopMost, WheelAction.Minimize,
            WheelAction.CloseWindow, WheelAction.OpenLauncher, WheelAction.LeftTwoThirds, WheelAction.DisplayLayouts];
        var store = SettingsStores.Portable(SettingsPath);
        store.Load();
        store.Save(migrated with { WheelOuterSlots = outer });

        Assert.Contains("\"ToggleTopMost\"", File.ReadAllText(SettingsPath));
        Assert.Equal(outer, SettingsStores.Portable(SettingsPath).Load().Value.WheelOuterSlots);
    }

    [Fact]
    public void UnknownShortAndNonArraySlotsAreFilledWithoutLosingOtherSettings()
    {
        var value = Load("""
            {"SchemaVersion":14,"Gap":21,"WheelInnerSlots":["Fill","Future",{"a":1},3,"None"],"WheelOuterSlots":"x"}
            """);

        Assert.Equal(21, value.Gap);
        Assert.Equal([WheelAction.Fill, .. WheelLayout.DefaultInnerSlots.Skip(1).Take(3), WheelAction.None,
            .. WheelLayout.DefaultInnerSlots.Skip(5)], value.WheelInnerSlots);
        Assert.Equal(WheelLayout.DefaultOuterSlots, value.WheelOuterSlots);
        var normalized = SettingsTransfer.Normalize(new() { WheelInnerSlots = null!, WheelOuterSlots = [] });
        Assert.Equal(WheelLayout.DefaultInnerSlots, normalized.WheelInnerSlots);
        Assert.Equal(WheelLayout.DefaultOuterSlots, normalized.WheelOuterSlots);
    }

    [Theory]
    [InlineData("36")]
    [InlineData("0")]
    [InlineData(" Fill ")]
    [InlineData("BottomRightQuarter, LeftTwoThirds")]
    [InlineData("Fill,Center")]
    public void SlotsAcceptOnlyASingleDefinedName(string text)
    {
        var value = Load($$"""{"SchemaVersion":14,"WheelOuterSlots":["{{text}}","closewindow"]}""");

        Assert.Equal(WheelLayout.DefaultOuterSlots[0], value.WheelOuterSlots[0]);
        Assert.Equal(WheelAction.CloseWindow, value.WheelOuterSlots[1]);
    }

    [Fact]
    public void SubmenuParentsStayUniqueAndOutOfTheInnerRing()
    {
        var value = SettingsTransfer.Normalize(new()
        {
            WheelInnerSlots = [.. Enumerable.Repeat(WheelAction.Thirds, 8)],
            WheelOuterSlots = [.. Enumerable.Repeat(WheelAction.DisplayLayouts, 8)],
        });

        Assert.All(value.WheelInnerSlots, action => Assert.Equal(WheelAction.None, action));
        Assert.Equal(WheelAction.DisplayLayouts, value.WheelOuterSlots[0]);
        Assert.All(value.WheelOuterSlots.Skip(1), action => Assert.Equal(WheelAction.None, action));
    }

    [Fact]
    public void ChangingOnlyASlotIsADifferenceThatCanBeAppliedAlone()
    {
        var current = new PortableSettings();
        var imported = current with
        {
            WheelOuterSlots = [WheelAction.CloseWindow, .. WheelLayout.DefaultOuterSlots.Skip(1)],
        };

        Assert.False(SettingsTransfer.HasChanges(current, new()));
        Assert.True(SettingsTransfer.HasChanges(current, imported));
        var difference = Assert.Single(SettingsTransfer.GetDifferences(current, imported));
        Assert.Equal(new SettingsTransferKey(SettingsField.WheelOuterSlots), difference.Key);
        SettingsTransfer.Export(SettingsPath, imported);
        var result = SettingsTransfer.Read(SettingsPath, current);
        Assert.Equal(imported.WheelOuterSlots,
            SettingsTransfer.Apply(current, result, [difference.Key]).WheelOuterSlots);
        Assert.Equal(current.WheelOuterSlots, SettingsTransfer.Apply(current, result, []).WheelOuterSlots);
    }

    [Theory]
    [InlineData(UiLanguage.Japanese)]
    [InlineData(UiLanguage.English)]
    [InlineData(UiLanguage.ChineseSimplified)]
    [InlineData(UiLanguage.ChineseTraditional)]
    public void WheelSettingCopyExistsInEveryLanguage(UiLanguage language)
    {
        var catalog = TextCatalog.Load(language);
        string[] keys =
        [
            "Nav_Wheel.Content", "Nav_Wheel.AutomationName", "Wheel_Title.Text", "Wheel_Lead.Text",
            "Wheel_LaunchTitle.Text", "Wheel_TriggerTitle.Text", "Wheel_TriggerDescription.Text",
            "Wheel_TriggerBox.AutomationName", "Wheel_TriggerOff.Content", "Wheel_TriggerAlt.Content",
            "Wheel_TriggerCtrlAlt.Content", "Wheel_TriggerShiftAlt.Content", "Wheel_HotkeyTitle.Text",
            "Wheel.Hotkey.Assigned", "Wheel.Hotkey.Unassigned", "Wheel_SlotsTitle.Text",
            "Wheel_SlotsDescription.Text", "Wheel_SlotTitle.Text", "Wheel_SlotBox.AutomationName",
            "Wheel_ActionTitle.Text", "Wheel_ActionBox.AutomationName", "Wheel_Reset.Content",
            "Wheel.Slot.Inner", "Wheel.Slot.Outer",
        ];
        Assert.All(keys.Concat(Enumerable.Range(0, WheelLayout.SlotCount).Select(i => $"Wheel.Position.{i}"))
            .Concat(WheelLayout.AssignableActions.Select(WheelLayout.TextKey)),
            key => Assert.Contains(key, catalog.Keys));
    }
}
