using Snapwell.Core.Settings;

namespace Snapwell.Core.Tests.Settings;

// プロセス全体の差し替え (Isolate) は他のテストに影響するため呼ばず、場所の計算だけを確かめる。
public sealed class SettingsStoresIsolationTests
{
    [Fact]
    public void IsolatedPathsStayUnderTheRootAndKeepRoamingAndLocalApart()
    {
        var root = Path.Combine(Path.GetTempPath(), "isolation-root");

        Assert.Equal(Path.Combine(root, "Roaming", "Snapwell", "settings.json"), SettingsStores.PortablePath(root));
        Assert.Equal(Path.Combine(root, "Local", "Snapwell", "device.json"), SettingsStores.DevicePath(root));
    }

    [Fact]
    public void PathsWithoutIsolationUseTheUserFolders()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.Equal(Path.Combine(roaming, "Snapwell", "settings.json"), SettingsStores.PortablePath(null));
        Assert.Equal(Path.Combine(local, "Snapwell", "device.json"), SettingsStores.DevicePath(null));
    }
}
