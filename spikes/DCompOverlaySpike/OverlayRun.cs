using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace DCompOverlaySpike;

/// <summary>コマンドラインで選ぶ条件。</summary>
internal readonly record struct OverlayOptions(bool Warp, bool Full, bool Layered, bool Shadow);

/// <summary>プレビューの表示と、自動検証の手順。</summary>
[SupportedOSPlatform("windows10.0.22000")]
internal static unsafe class OverlayRun
{
    private const int MeasuredFrames = 120;
    private const int GpuFrames = 60;
    private const int RecoveryFrames = 10;
    private const int RecreateCycles = 10;

    /// <summary>ばねで動くプレビューを、指定した秒数だけ表示する。</summary>
    public static int Preview(OverlayOptions options, double seconds)
    {
        var scene = CreateScene(options.Full, out _);
        using var window = new OverlayWindow(options.Layered);
        using var graphics = new OverlayGraphics(window.Handle, options.Warp, options.Shadow);
        Open(window, graphics, scene);
        Console.WriteLine($"アダプター: {graphics.AdapterName}、領域: {scene.Region}");
        var started = Stopwatch.GetTimestamp();
        RunFrames(graphics, scene, () => Stopwatch.GetElapsedTime(started).TotalSeconds < seconds);
        return 0;
    }

    /// <summary>全項目を検証し、結果を表で出す。すべて通れば 0 を返す。</summary>
    public static int Verify(OverlayOptions options)
    {
        var report = new Report();
        var scene = CreateScene(options.Full, out var display);
        report.AddMemory("起動直後 (ウィンドウ作成前)", null);

        using var window = new OverlayWindow(options.Layered);
        using var graphics = new OverlayGraphics(window.Handle, options.Warp, options.Shadow);
        var idlePeriod = CompositionPeriod();
        var points = HitTestPoints(scene);
        var behind = HitTest(points);
        var foreground = PInvoke.GetForegroundWindow();
        var opened = Open(window, graphics, scene);
        var foregroundShown = PInvoke.GetForegroundWindow();
        report.Check("フォーカス非奪取", foreground == foregroundShown && foregroundShown != window.Handle,
            $"表示前 {Hex(foreground)} / 表示後 {Hex(foregroundShown)}");

        var style = (WINDOW_EX_STYLE)PInvoke.GetWindowLongPtr(window.Handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        report.Check("拡張スタイル", style == window.ExpectedStyle,
            $"0x{(uint)style:X8}、期待 0x{(uint)window.ExpectedStyle:X8}");
        CheckHitTest(report, window, points, behind);

        // 最初のフレームはシェーダーの準備などが入るため、Open の中で別に測ってある。
        var frames = RunFrames(graphics, scene, MeasuredFrames, out var processorMs);
        var activePeriod = CompositionPeriod();
        var foregroundAfter = PInvoke.GetForegroundWindow();
        report.Check("描画後もフォーカスを持たない", foregroundAfter != window.Handle, Hex(foregroundAfter));
        report.Check($"{MeasuredFrames} フレームの描画", frames.Count == MeasuredFrames,
            $"{frames.Count} フレーム、間隔の中央値 {Report.Percentile(frames.Select(frame => frame.Interval), 0.5):F2} ms");
        CheckPixel(report, "画面に出ていること", window, graphics, scene);
        report.AddMemory("表示中", graphics.QueryVideoMemory());
        var completed = MeasureGpuCompletion(report, graphics, scene);

        graphics.ReleaseDevices();
        var lost = Stopwatch.GetTimestamp();
        graphics.CreateDevices();
        graphics.CreateSurface(scene.Region.Width, scene.Region.Height);
        var recovered = RunFrames(graphics, scene, RecoveryFrames, out _);
        report.Check("デバイスの破棄からの復帰", recovered.Count == RecoveryFrames,
            $"再生成と {recovered.Count} フレームで {Stopwatch.GetElapsedTime(lost).TotalMilliseconds:F1} ms");
        CheckPixel(report, "復帰後に画面に出ていること", window, graphics, scene);

        window.Hide();
        graphics.ReleaseSurface();
        Settle();
        report.Check("非表示", !PInvoke.IsWindowVisible(window.Handle), "IsWindowVisible = false");
        report.AddMemory("非表示 (サーフェスだけ解放)", graphics.QueryVideoMemory());

        var surfaceReopen = Measure(() => Reopen(window, graphics, scene));
        CheckPixel(report, "再表示で画面に出ていること", window, graphics, scene);

        window.Hide();
        graphics.ReleaseDevices();
        Settle();
        report.AddMemory("非表示 (デバイスも解放)", null);
        var deviceReopen = Measure(() =>
        {
            graphics.CreateDevices();
            Reopen(window, graphics, scene);
        });
        CheckPixel(report, "デバイスの再生成後に画面に出ていること", window, graphics, scene);

        // 非表示のたびにデバイスまで手放す設計で、メモリーが積み上がらないかを見る。
        for (var cycle = 0; cycle < RecreateCycles; cycle++)
        {
            graphics.CreateDevices();
            Reopen(window, graphics, scene);
            PInvoke.DwmFlush().ThrowOnFailure();
            window.Hide();
            graphics.ReleaseDevices();
        }

        Settle();
        report.AddMemory($"デバイスの作り直しを {RecreateCycles} 回くり返した後", null);

        report.Print($"""
            環境: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})、{display}
            アダプター: {graphics.AdapterName} ({(graphics.IsWarp ? "WARP" : "ハードウェア")})
            領域: {scene.Region.Width} x {scene.Region.Height} px
            WS_EX_LAYERED: {OnOff(options.Layered)}、影: {OnOff(options.Shadow)}
            DWM の合成の周期: 表示前 {idlePeriod:F2} ms、連続描画の直後 {activePeriod:F2} ms
            """);
        report.PrintTimings(
        [
            ("合計 (描画 + Present + Commit)", [.. frames.Select(frame => frame.Cost.Total)]),
            ("  描画", [.. frames.Select(frame => frame.Cost.Draw)]),
            ("  Present", [.. frames.Select(frame => frame.Cost.Present)]),
            ("  Commit", [.. frames.Select(frame => frame.Cost.Commit)]),
            ($"描画の完了まで (別の {GpuFrames} フレーム)", completed),
        ]);
        Console.WriteLine($"""

            プロセスの CPU 時間: {processorMs / MeasuredFrames:F2} ms/フレーム
            最初の表示: デバイス {opened.Devices:F1} ms、サーフェス {opened.Surface:F1} ms、最初のフレーム {opened.Frame:F1} ms
            再表示: サーフェスだけ {surfaceReopen:F1} ms、デバイスから {deviceReopen:F1} ms
            """);
        return report.Conclude() ? 0 : 1;
    }

    private static SpringScene CreateScene(bool full, out string display)
    {
        var monitor = PInvoke.MonitorFromPoint(default, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTOPRIMARY);
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (!PInvoke.GetMonitorInfo(monitor, ref info))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "モニターの情報を取れない。");
        }

        PInvoke.GetDpiForMonitor(monitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out var dpi, out _).ThrowOnFailure();
        var mode = new DEVMODEW { dmSize = (ushort)sizeof(DEVMODEW) };
        PInvoke.EnumDisplaySettings(null, ENUM_DISPLAY_SETTINGS_MODE.ENUM_CURRENT_SETTINGS, ref mode);
        display = $"{info.rcMonitor.Width} x {info.rcMonitor.Height}、DPI {dpi}、{mode.dmDisplayFrequency} Hz";
        var work = info.rcWork;
        var area = new Rectangle(work.X, work.Y, full ? work.Width : work.Width / 2, work.Height);
        return new(area, dpi / 96f);
    }

    /// <summary>デバイスとサーフェスを作り、最初のフレームを出してから表示する。段階ごとの所要 (ms) を返す。</summary>
    private static (double Devices, double Surface, double Frame) Open(OverlayWindow window,
        OverlayGraphics graphics, SpringScene scene)
    {
        window.Place(scene.Region);
        var devices = Measure(graphics.CreateDevices);
        var surface = Measure(() => graphics.CreateSurface(scene.Region.Width, scene.Region.Height));
        var frame = Measure(() => RenderOrRecover(graphics, scene));
        window.Show();
        OverlayWindow.PumpMessages();
        return (devices, surface, frame);
    }

    private static void Reopen(OverlayWindow window, OverlayGraphics graphics, SpringScene scene)
    {
        graphics.CreateSurface(scene.Region.Width, scene.Region.Height);
        RenderOrRecover(graphics, scene);
        window.Show();
    }

    private static List<(FrameCost Cost, double Interval)> RunFrames(OverlayGraphics graphics, SpringScene scene,
        int count, out double processorMs)
    {
        using var process = Process.GetCurrentProcess();
        var before = process.TotalProcessorTime;
        var remaining = count;
        var frames = RunFrames(graphics, scene, () => remaining-- > 0);
        process.Refresh();
        processorMs = (process.TotalProcessorTime - before).TotalMilliseconds;
        return frames;
    }

    private static List<(FrameCost Cost, double Interval)> RunFrames(OverlayGraphics graphics, SpringScene scene,
        Func<bool> next)
    {
        var frames = new List<(FrameCost, double)>(MeasuredFrames);
        PInvoke.DwmFlush().ThrowOnFailure();
        var last = Stopwatch.GetTimestamp();
        while (next())
        {
            OverlayWindow.PumpMessages();
            var now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(last, now);
            last = now;
            scene.Advance(elapsed.TotalSeconds);
            frames.Add((RenderOrRecover(graphics, scene), elapsed.TotalMilliseconds));
            PInvoke.DwmFlush().ThrowOnFailure();
        }

        return frames;
    }

    /// <summary>1 フレームを描く。デバイスが失われていたら一度だけ作り直して描き直す。</summary>
    private static FrameCost RenderOrRecover(OverlayGraphics graphics, SpringScene scene)
    {
        if (graphics.Render(scene) is { } cost)
        {
            return cost;
        }

        Console.Error.WriteLine("デバイスが失われたため作り直す。");
        graphics.CreateDevices();
        graphics.CreateSurface(scene.Region.Width, scene.Region.Height);
        return graphics.Render(scene) ?? throw new InvalidOperationException("作り直した直後に再びデバイスを失った。");
    }

    /// <summary>描画の開始から GPU の完了までを測る。待ちが混ざるので、通常の測定とは分ける。</summary>
    private static List<double> MeasureGpuCompletion(Report report, OverlayGraphics graphics,
        SpringScene scene)
    {
        var results = new List<double>(GpuFrames);
        for (var index = 0; index < GpuFrames; index++)
        {
            OverlayWindow.PumpMessages();
            scene.Advance(1.0 / 60);
            try
            {
                results.Add(Measure(() =>
                {
                    RenderOrRecover(graphics, scene);
                    graphics.WaitForGpu();
                }));
            }
            catch (Exception exception) when (exception is TimeoutException or InvalidOperationException)
            {
                report.Check("描画の完了の測定", false, $"{index + 1} フレーム目で中断: {exception.Message}");
                return [];
            }

            PInvoke.DwmFlush().ThrowOnFailure();
        }

        report.Check("描画の完了の測定", true, $"{results.Count} フレームとも GetData が S_OK");
        return results;
    }

    /// <summary>
    /// 表示の前に記録した背面のウィンドウが、表示後も同じ座標で返ることを確かめる。
    /// 「自分ではない」だけでは、無関係な最前面のウィンドウや NULL も透過と見なしてしまうため。
    /// </summary>
    private static void CheckHitTest(Report report, OverlayWindow window, Point[] points, nint[] behind)
    {
        WaitForComposition();
        AddHitTest(report, "クリック透過 (自プロセス)", window, behind, HitTest(points));
        AddHitTest(report, "クリック透過 (別プロセス)", window, behind, Array.ConvertAll(points, HitTestProbe.Query));
    }

    private static void AddHitTest(Report report, string name, OverlayWindow window, nint[] behind, nint[] hits)
    {
        var own = (nint)window.Handle.Value;
        // 自分が返れば透過していない。それ以外で背面と一致しなければ、途中で画面が変わったとみて合否を決めない。
        bool? passed = hits.Contains(own) ? false
            : !behind.Contains(0) && !behind.Contains(own) && hits.SequenceEqual(behind) ? true
            : null;
        report.Check(name, passed, $"中央 0x{hits[0]:X} (背面 0x{behind[0]:X}) / 区画 0x{hits[1]:X} " +
            $"(背面 0x{behind[1]:X})、自分 0x{own:X}");
    }

    private static nint[] HitTest(Point[] points) =>
        Array.ConvertAll(points, point => (nint)PInvoke.WindowFromPoint(point).Value);

    /// <summary>領域の中央と、最初の区画の中央。画面の座標。</summary>
    private static Point[] HitTestPoints(SpringScene scene)
    {
        var region = scene.Region;
        return
        [
            new(region.X + region.Width / 2, region.Y + region.Height / 2),
            new(region.X + (int)scene.Current.Center.X, region.Y + (int)scene.Current.Center.Y),
        ];
    }

    /// <summary>不透明な予測点の色を画面から読み、合成の結果に出ていることを確かめる。</summary>
    private static void CheckPixel(Report report, string name, OverlayWindow window, OverlayGraphics graphics,
        SpringScene scene)
    {
        RenderOrRecover(graphics, scene);
        WaitForComposition();
        var screen = PInvoke.GetDC(default);
        var point = new Point(scene.Region.X + (int)scene.Prediction.X, scene.Region.Y + (int)scene.Prediction.Y);
        var color = PInvoke.GetPixel(screen, point.X, point.Y).Value;
        PInvoke.ReleaseDC(default, screen);
        var (r, g, b) = ((int)(color & 0xFF), (int)(color >> 8 & 0xFF), (int)(color >> 16 & 0xFF));
        var expected = OverlayGraphics.PointRgb;
        // 色の補正や丸めのずれを許す。HDR では色が変わるため合わない可能性がある (実機未確認)。
        var matches = Math.Abs(r - expected.R) <= 8 && Math.Abs(g - expected.G) <= 8 && Math.Abs(b - expected.B) <= 8;
        var detail = $"予測点 ({r}, {g}, {b})、期待 ({expected.R}, {expected.G}, {expected.B})";
        // 他のウィンドウが上に重なっていれば、色が違っても描画の失敗とは言えない。
        var cover = matches ? default : FindCover(window.Handle, point);
        report.Check(name, matches ? true : cover.IsNull ? false : null,
            cover.IsNull ? detail : $"{detail}、上に重なるウィンドウ {Hex(cover)}");
    }

    /// <summary>自分より手前にあり、その座標を覆う見えているウィンドウ。なければ NULL。</summary>
    private static HWND FindCover(HWND window, Point point)
    {
        var above = PInvoke.GetWindow(window, GET_WINDOW_CMD.GW_HWNDPREV);
        while (!above.IsNull)
        {
            // 別の仮想デスクトップなどの、見えないのに IsWindowVisible が真のウィンドウ (クローク) を除く。
            uint cloaked = 0;
            PInvoke.DwmGetWindowAttribute(above, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(uint));
            if (PInvoke.IsWindowVisible(above) && cloaked == 0 && PInvoke.GetWindowRect(above, out var bounds) &&
                bounds.left <= point.X && point.X < bounds.right && bounds.top <= point.Y && point.Y < bounds.bottom)
            {
                return above;
            }

            above = PInvoke.GetWindow(above, GET_WINDOW_CMD.GW_HWNDPREV);
        }

        return default;
    }

    /// <summary>出したフレームが画面に載るまで、合成を数回待つ。</summary>
    private static void WaitForComposition()
    {
        for (var index = 0; index < 3; index++)
        {
            OverlayWindow.PumpMessages();
            PInvoke.DwmFlush().ThrowOnFailure();
        }
    }

    private static void Settle()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < 1)
        {
            OverlayWindow.PumpMessages();
            Thread.Sleep(10);
        }
    }

    private static double Measure(Action action)
    {
        var start = Stopwatch.GetTimestamp();
        action();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    /// <summary>DWM が報告する合成の周期 (ms)。動的リフレッシュ レートでは、設定の Hz と一致しないことがある。</summary>
    private static double CompositionPeriod()
    {
        var info = new DWM_TIMING_INFO { cbSize = (uint)sizeof(DWM_TIMING_INFO) };
        PInvoke.DwmGetCompositionTimingInfo(default, out info).ThrowOnFailure();
        return info.qpcRefreshPeriod * 1000.0 / Stopwatch.Frequency;
    }

    private static string OnOff(bool value) => value ? "あり" : "なし";

    private static string Hex(HWND window) =>
        "0x" + ((nint)window.Value).ToString("X", CultureInfo.InvariantCulture);
}
