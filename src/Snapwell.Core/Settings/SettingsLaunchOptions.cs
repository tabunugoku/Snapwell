namespace Snapwell.Core.Settings;

/// <summary>設定画面の exe の起動引数を解析した結果。</summary>
public sealed record SettingsLaunchOptions(bool IsSetup, bool IsSmokeTest)
{
    /// <summary>自己診断は、起動中の設定画面に干渉しないよう、二重起動の制限を使わない。</summary>
    public bool ShouldAcquireSingleInstance => !IsSmokeTest;

    /// <summary>exe のパスを除いた引数を解析する。大文字小文字を区別し、知らない引数は無視する。</summary>
    public static SettingsLaunchOptions Parse(IEnumerable<string> args)
    {
        var setup = false;
        var smokeTest = false;
        foreach (var argument in args)
        {
            setup |= string.Equals(argument, "--setup", StringComparison.Ordinal);
            smokeTest |= string.Equals(argument, "--smoke-test", StringComparison.Ordinal);
        }

        return new(setup, smokeTest);
    }
}
