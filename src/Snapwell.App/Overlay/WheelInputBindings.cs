using Snapwell.Core.Commands;
using Snapwell.Platform.Hooks;

namespace Snapwell.App.Overlay;

/// <summary>通常の操作やランチャーと重ならない、ホイール表示中の入力 ID。</summary>
internal enum WheelInput
{
    Cancel = 0x12000, Accept, Left, Right, Up, Down, Fill, Center, Restore, Thirds, NextMonitor, Layouts, Grow, Shrink,
}

/// <summary>ホイールを開いている間だけ有効なキーの定義。</summary>
internal static class WheelInputBindings
{
    internal static IReadOnlyList<HotkeyBinding> All { get; } =
    [
        Bind(WheelInput.Cancel, 0x1B),
        Bind(WheelInput.Accept, 0x0D),
        Bind(WheelInput.Accept, 0x20),
        Bind(WheelInput.Left, 0x25),
        Bind(WheelInput.Up, 0x26),
        Bind(WheelInput.Right, 0x27),
        Bind(WheelInput.Down, 0x28),
        Bind(WheelInput.Fill, 0x46),
        Bind(WheelInput.Center, 0x43),
        Bind(WheelInput.Restore, 0x5A),
        Bind(WheelInput.Thirds, 0x54),
        Bind(WheelInput.NextMonitor, 0x4E),
        Bind(WheelInput.Layouts, 0x4C),
        // 「=」と同じキーは Shift の有無どちらでも拡大にする。
        Bind(WheelInput.Grow, 0xBB),
        Bind(WheelInput.Grow, 0xBB, KeyModifiers.Shift),
        Bind(WheelInput.Grow, 0x6B),
        Bind(WheelInput.Shrink, 0xBD),
        Bind(WheelInput.Shrink, 0x6D),
    ];

    private static HotkeyBinding Bind(WheelInput input, uint key, KeyModifiers modifiers = KeyModifiers.None) =>
        new((int)input, modifiers, key, Suppress: true, AllowRepeat: false);

    internal static bool Contains(int id) => id is >= (int)WheelInput.Cancel and <= (int)WheelInput.Shrink;

    /// <summary>再開・開閉・ランチャーの通常のキーを残し、重ならない一時キーを足す。</summary>
    internal static IReadOnlyList<HotkeyBinding> Create(IEnumerable<HotkeyBinding> normal)
    {
        static KeyChordSpec Chord(HotkeyBinding binding) => new((ChordModifiers)binding.Modifiers, binding.VirtualKey);
        var kept = normal.Where(binding => binding.Id is (int)WindowCommand.ToggleEnabled or
                (int)WindowCommand.OpenWheel or (int)WindowCommand.OpenLauncher)
            // 押し続けて開閉を繰り返さない。
            .Select(binding => binding with { AllowRepeat = false }).ToArray();
        var available = HotkeyCatalog.AvailableTemporaryChords(All.Select(Chord), kept.Select(Chord)).ToHashSet();
        return [.. kept, .. All.Where(binding => available.Contains(Chord(binding)))];
    }
}
