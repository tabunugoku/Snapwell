using System.Diagnostics;
using System.Security.Principal;
using Microsoft.UI.Xaml;
using Snapwell.Core.Localization;
using Snapwell.Core.Settings;
using Snapwell.Settings.Localization;
using Snapwell.Settings.Setup;

namespace Snapwell.Settings;

/// <summary>設定画面のアプリケーション。</summary>
public partial class App : Application
{
    // ウィンドウだけでなく、アプリが終了するまで Mutex を保持する。
    private SingleInstance? _instance;
    private Window? _window;
    private readonly SettingsLaunchOptions _options;

    /// <summary>XAML のリソースを読み込む。</summary>
    public App()
    {
        _options = SettingsLaunchOptions.Parse(Environment.GetCommandLineArgs().Skip(1));
        // 言語の取得も設定ファイルを読む (壊れていれば退避する) ため、それより前に保存場所を差し替える。
        if (_options.IsSmokeTest) { IsolateSmokeTestData(); }
        var language = SettingsLanguage.Resolve();
        UiText.Use(language);
        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = language.ToTag();
        InitializeComponent();
    }

    /// <summary>設定のウィンドウを開く。</summary>
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (!_options.ShouldAcquireSingleInstance)
        {
            LaunchSmokeTest();
            return;
        }

        // コンストラクターの中では Application.Resources を読めない (E_UNEXPECTED、ARM64 の NativeAOT で確認)。
        // 書体の差し替えは、スタイルが使われる前の、窓を作る直前に行う。
        SettingsLanguage.ApplyFonts(Resources, UiText.Current.Language);
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new InvalidOperationException("ユーザーの SID を取得できない。");
        var setup = _options.IsSetup;
        _instance = SingleInstance.TryAcquire(sid, setup);
        if (_instance is null)
        {
            // 通常画面に当たった --setup は、未完了のまま次の起動に案内を残す。
            SettingsWindowActivator.Activate(sid);
            Exit();
            return;
        }

        _window = setup ? new SetupWindow() : new MainWindow();
        if (setup) { _window.Title = UiText.Current.Get("Window.SetupTitle"); }
        if (_window.Content is FrameworkElement root) { root.Language = UiText.Current.Language.ToTag(); }
        _window.Closed += (_, _) => _instance.Dispose();
        _window.Activate();
    }

    // 利用者のファイルの代わりに、既定値を書いた一時フォルダーを使う。終了時に消す (強制終了では残る)。
    private static void IsolateSmokeTestData()
    {
        var root = Path.Combine(Path.GetTempPath(), "Snapwell-smoke-" + Guid.NewGuid().ToString("N"));
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"smoke test: could not delete {root}: {exception.Message}");
            }
        };
        SettingsStores.Isolate(root);
        // 保存済みの利用者と同じ読み取りの経路を通すため、既定値を書いておく。
        SettingsStores.Portable().Save(new PortableSettings());
        SettingsStores.Device().Save(new DeviceState());
    }

    // 自己診断は結果を終了コードで返す。起動中の設定画面には触れないため、二重起動の制限を使わない。
    private void LaunchSmokeTest()
    {
        // 途中でウィンドウが閉じられた場合などを成功にしない。全ページを通過したときだけ 0 にする。
        Environment.ExitCode = 1;
        // Loaded や async void の例外はページ切替の try に届かないため、ここで受けてすぐ終了する。
        UnhandledException += (_, e) =>
        {
            e.Handled = true;
            ReportSmokeTestFailure((_window as MainWindow)?.SmokeTestPage, $"{e.Message}\n{e.Exception}");
            Environment.Exit(1);
        };
        try
        {
            SettingsLanguage.ApplyFonts(Resources, UiText.Current.Language);
            _window = new MainWindow(smokeTest: true);
            _window.Activate();
        }
        catch (Exception exception)
        {
            ReportSmokeTestFailure(null, exception);
            Environment.Exit(1);
        }
    }

    /// <summary>自己診断の失敗を、ページ名と例外を付けて出力する。</summary>
    internal static void ReportSmokeTestFailure(string? page, object detail)
    {
        var message = $"smoke test failed: page={page ?? "(startup)"}\n{detail}";
        Console.Error.WriteLine(message);
        Debug.WriteLine(message);
    }
}
