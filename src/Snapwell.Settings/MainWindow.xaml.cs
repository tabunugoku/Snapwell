using System.Diagnostics;
using System.Reflection;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Snapwell.Core.Localization;
using Snapwell.Core.Updates;
using Snapwell.Settings.Controls;
using Snapwell.Settings.Localization;
using Snapwell.Settings.Pages;
using Windows.Graphics;
using Windows.UI;

namespace Snapwell.Settings;

/// <summary>設定のメインウィンドウ。</summary>
public sealed partial class MainWindow : Window
{
    private readonly SettingsSession _session = new();
    private readonly bool _smokeTest;
    private bool _initialSizeSet;
    private bool _allowClose;
    private bool _closeDialogOpen;

    /// <summary>自己診断で最後に開いたページの名前。</summary>
    internal string? SmokeTestPage { get; private set; }

    /// <summary>XAML の要素を組み立てる。自己診断では、全ページを開いてから自分で閉じる。</summary>
    public MainWindow(bool smokeTest = false)
    {
        _smokeTest = smokeTest;
        SpringExpander.ReduceMotion = () => _session.Current.ReduceMotion;
        InitializeComponent();
        var version = DisplayVersion.Format(typeof(MainWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
        VersionLabel.Visibility = version is null ? Visibility.Collapsed : Visibility.Visible;
        if (version is not null)
        {
            VersionLabel.Text = UiText.Current.Format("MainWindow.Version", ("0", version));
        }
        GitHubLink.RegisterPropertyChangedCallback(Control.FocusStateProperty, (_, _) =>
            GitHubKeyboardFocusOutline.Visibility = GitHubLink.FocusState == FocusState.Keyboard
                ? Visibility.Visible : Visibility.Collapsed);
        SidebarToggleButton.RegisterPropertyChangedCallback(Control.FocusStateProperty, (_, _) =>
            SidebarToggleKeyboardFocusOutline.Visibility = SidebarToggleButton.FocusState == FocusState.Keyboard
                ? Visibility.Visible : Visibility.Collapsed);
        Navigation.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) => UpdateSidebarState());
        UpdateSidebarState();
        // 通常の二重起動が自己診断の窓を前面に出さないよう、検索に使われる題名を避ける。
        Title = smokeTest ? "Snapwell smoke test" : UiText.Current.Get("Window.SettingsTitle");
        Root.Language = UiText.Current.Language.ToTag();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        UpdateTitleBarColors();
        Root.ActualThemeChanged += Root_ActualThemeChanged;

        // タスクバーのアイコン。exe の隣に置いた .ico を使い、無ければ既定のまま (設定画面は動く)。
        var icon = Path.Combine(AppContext.BaseDirectory, "snapwell.ico");
        if (File.Exists(icon))
        {
            AppWindow.SetIcon(icon);
        }

        _session.Changed += Session_Changed;
        _session.Reloaded += Session_Reloaded;
        AppWindow.Closing += AppWindow_Closing;
        LoadNotice.Message = _session.LoadMessage ?? "";
        LoadNotice.IsOpen = _session.LoadMessage is not null;
        Navigation.SelectedItem = Navigation.MenuItems[0];
        UpdateStatus();
    }

    private void Root_ActualThemeChanged(FrameworkElement sender, object args) => UpdateTitleBarColors();

    private void UpdateTitleBarColors()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        var isDark = Root.ActualTheme switch
        {
            ElementTheme.Dark => true,
            ElementTheme.Light => false,
            _ => Application.Current.RequestedTheme == ApplicationTheme.Dark,
        };
        var foreground = isDark
            ? Color.FromArgb(0xFF, 0xE6, 0xE6, 0xE3)
            : Color.FromArgb(0xFF, 0x2F, 0x34, 0x37);
        var muted = isDark
            ? Color.FromArgb(0xFF, 0x9B, 0x9A, 0x97)
            : Color.FromArgb(0xFF, 0x78, 0x77, 0x74);
        var hoverBackground = isDark
            ? Color.FromArgb(0xFF, 0x25, 0x25, 0x24)
            : Color.FromArgb(0xFF, 0xF9, 0xF9, 0xF8);

        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonHoverBackgroundColor = hoverBackground;
        titleBar.ButtonPressedBackgroundColor = hoverBackground;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = muted;
    }

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialSizeSet)
        {
            return;
        }

        _initialSizeSet = true;
        // 開閉ボタンが先頭の Tab 位置でも、開いた直後のフォーカスは選択中のページの項目に置く。
        (Navigation.SelectedItem as Control)?.Focus(FocusState.Programmatic);
        var scale = Root.XamlRoot.RasterizationScale;
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Resize(new SizeInt32(Math.Min((int)(1060 * scale), workArea.Width),
            Math.Min((int)(780 * scale), workArea.Height)));
        MinimumWindowSize.Apply(WinRT.Interop.WindowNative.GetWindowHandle(this), 900, 560);
        if (_smokeTest)
        {
            DispatcherQueue.TryEnqueue(RunSmokeTest);
        }
    }

    // XAML の読み込み・バインド・レイアウトの例外を見つけるため、全ページを順に開く。保存も OS 設定の変更もしない。
    private async void RunSmokeTest()
    {
        try
        {
            var pages = Navigation.MenuItems.OfType<NavigationViewItem>().ToArray();
            foreach (var item in pages)
            {
                SmokeTestPage = item.Tag as string;
                Console.Error.WriteLine($"smoke test: showing {SmokeTestPage}");
                ShowPage(item);
                Root.UpdateLayout();
                // Loaded と、その中で始まるファイルの読み取りに順番を回してから、次のページへ進む。
                await Task.Delay(500);
                if (PageHost.Content is not FrameworkElement { IsLoaded: true })
                {
                    throw new InvalidOperationException("The page was not loaded.");
                }

                Root.UpdateLayout();
            }

            // 開閉でのレイアウトと表示状態の例外も見る。
            SmokeTestPage = "sidebar";
            foreach (var open in new[] { false, true })
            {
                Console.Error.WriteLine($"smoke test: sidebar open={open}");
                Navigation.IsPaneOpen = open;
                Root.UpdateLayout();
                await Task.Delay(500);
                Root.UpdateLayout();
                if ((PaneFooterRoot.Visibility == Visibility.Visible) != open)
                {
                    throw new InvalidOperationException("The sidebar state was not applied.");
                }
            }

            // 検証スクリプトは、引数を無視して終了コード 0 で終わる exe と区別するため、この行を求める。
            Console.Error.WriteLine($"smoke test passed: pages={pages.Length}");
            Environment.ExitCode = 0;
        }
        catch (Exception exception)
        {
            App.ReportSmokeTestFailure(SmokeTestPage, exception);
            Environment.ExitCode = 1;
        }

        // 編集中の値があっても確認を出さず、保存せずに閉じる。
        _allowClose = true;
        Close();
    }

    private void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item)
        {
            return;
        }

        ShowPage(item);
    }

    private void ShowPage(NavigationViewItem item)
    {
        PageHost.Content = (item.Tag as string) switch
        {
            "general" => new GeneralPage(_session),
            "feel" => new FeelPage(_session),
            "hotkeys" => new HotkeysPage(_session),
            "rules" => new RulesPage(_session),
            "os" => new OsPage(),
            "backup" => new BackupPage(_session, WinRT.Interop.WindowNative.GetWindowHandle(this)),
            "launcher" => new LauncherPage(_session),
            "wheel" => new WheelPage(_session),
            "look" => new LookPage(_session),
            _ => new GridPage(_session),
        };
    }

    private void Session_Changed(object? sender, EventArgs e)
    {
        ShowSessionNotice();
        UpdateStatus();
    }

    private void Session_Reloaded(object? sender, EventArgs e)
    {
        if (PageHost.Content is Control previous) { previous.IsEnabled = false; }
        if (Navigation.SelectedItem is NavigationViewItem item) { ShowPage(item); }
        ShowSessionNotice();
        UpdateStatus();
    }

    private void ShowSessionNotice()
    {
        SaveNotice.Message = _session.SyncMessage ?? "";
        SaveNotice.Severity = _session.HasChanges || _session.IsReadOnly
            ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
        SaveNotice.IsOpen = _session.SyncMessage is not null;
    }

    private void UpdateStatus()
    {
        SaveButton.IsEnabled = !_session.IsReadOnly && !_session.IsTransferInProgress;
        // ブラウザーを開くだけのフッターは、設定の転送中も操作できるようにする。
        foreach (var item in Navigation.MenuItems.OfType<NavigationViewItem>())
        {
            item.IsEnabled = !_session.IsTransferInProgress;
        }
        PageHost.IsEnabled = !_session.IsTransferInProgress;
        ChangeStatus.Text = _session.IsReadOnly ? UiText.Current.Get("MainWindow.Status.ReadOnly")
            : _session.HasChanges ? UiText.Current.Get("MainWindow.Status.Changed")
            : UiText.Current.Get("MainWindow.Status.SavingApplies");
    }

    private void SidebarToggleButton_Click(object sender, RoutedEventArgs e) =>
        Navigation.IsPaneOpen = !Navigation.IsPaneOpen;

    // 開閉の経路を問わず、表示を IsPaneOpen に合わせる。
    private void UpdateSidebarState()
    {
        var open = Navigation.IsPaneOpen;
        // 畳んだ幅ではフッターが折り返すので隠す。見えないリンクに Tab が止まるのも防ぐ。
        PaneFooterRoot.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in Navigation.MenuItems.OfType<NavigationViewItem>())
        {
            var label = UiText.Current.Get(Loc.GetUid(item) + ".Content");
            ((Panel)item.Content).Children.OfType<TextBlock>().Single().Visibility =
                open ? Visibility.Visible : Visibility.Collapsed;
            // ラベルを隠すと項目の名前が内容から取れなくなるため、明示する。
            AutomationProperties.SetName(item, label);
            ToolTipService.SetToolTip(item, open ? null : label);
        }

        var name = open ? UiText.Current.Get("MainWindow.Sidebar.Collapse")
            : UiText.Current.Get("MainWindow.Sidebar.Expand");
        AutomationProperties.SetName(SidebarToggleButton, name);
        ToolTipService.SetToolTip(SidebarToggleButton, name);
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Save();

    private void GitHubLink_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(RepositoryLinks.Repository.AbsoluteUri)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
            or InvalidOperationException or System.Security.SecurityException)
        {
            SaveNotice.Message = UiText.Current.Get("MainWindow.GitHubOpenFailed");
            SaveNotice.Severity = InfoBarSeverity.Error;
            SaveNotice.IsOpen = true;
        }
    }

    private bool Save()
    {
        PageHost.Focus(FocusState.Programmatic);
        var saved = _session.TrySave(out var message);
        SaveNotice.Message = message;
        SaveNotice.Severity = saved ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        SaveNotice.IsOpen = true;
        return saved;
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            return;
        }

        // 取り込みのダイアログと終了確認を重ねず、ピッカーの所有ウィンドウも残す。
        if (_session.IsTransferInProgress)
        {
            args.Cancel = true;
            return;
        }

        // NumberBox の編集中の文字列も、フォーカスを外して確定させてから判断する。
        PageHost.Focus(FocusState.Programmatic);
        if (!_session.HasChanges)
        {
            return;
        }

        args.Cancel = true;
        if (_closeDialogOpen)
        {
            return;
        }

        _closeDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = UiText.Current.Get("MainWindow.Close.Title"),
                Content = UiText.Current.Get("MainWindow.Close.Message"),
                PrimaryButtonText = UiText.Current.Get("Common.SaveAndClose"),
                SecondaryButtonText = UiText.Current.Get("Common.CloseWithoutSaving"),
                CloseButtonText = UiText.Current.Get("Common.Cancel"),
                IsPrimaryButtonEnabled = !_session.IsReadOnly,
                DefaultButton = ContentDialogButton.Close,
            };
            Dialogs.DialogButtons.UseSnapwellColors(dialog);
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Secondary || result == ContentDialogResult.Primary && Save())
            {
                _allowClose = true;
                Close();
            }
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or
            InvalidOperationException)
        {
            // 別のダイアログが開いていると確認を出せない。終了は取り消したまま、編集中の値を守る。
        }
        finally
        {
            _closeDialogOpen = false;
        }
    }
}
