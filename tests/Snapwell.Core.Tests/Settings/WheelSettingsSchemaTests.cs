using Snapwell.Core.Commands;
using Snapwell.Core.Localization;
using Snapwell.Core.Settings;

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
            "Launcher_WheelTitle.Text", "Launcher_WheelTriggerTitle.Text", "Launcher_WheelTriggerDescription.Text",
            "Launcher_WheelTriggerBox.AutomationName", "Launcher_WheelTriggerOff.Content",
            "Launcher_WheelTriggerAlt.Content", "Launcher_WheelTriggerCtrlAlt.Content",
            "Launcher_WheelTriggerShiftAlt.Content",
        ];
        Assert.All(keys, key => Assert.Contains(key, catalog.Keys));
    }
}
