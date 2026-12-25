using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using Windows.Win32;

namespace DCompOverlaySpike;

/// <summary>
/// 別プロセスから <c>WindowFromPoint</c> を呼ぶ。同じスレッドのウィンドウどうしだけで効く透過 (HTTRANSPARENT) を、
/// 他のアプリへのクリック透過と取り違えないため。
/// </summary>
internal static class HitTestProbe
{
    /// <summary>子プロセスとして起動するときの引数。</summary>
    public const string Argument = "--hit-test";

    /// <summary>子プロセスの本体。座標にあるウィンドウのハンドルを出力する。</summary>
    public static unsafe int RunChild(string x, string y)
    {
        var point = new Point(int.Parse(x, CultureInfo.InvariantCulture), int.Parse(y, CultureInfo.InvariantCulture));
        Console.WriteLine(((nint)PInvoke.WindowFromPoint(point).Value).ToString(CultureInfo.InvariantCulture));
        return 0;
    }

    /// <summary>子プロセスを起動し、その座標にあるウィンドウのハンドルを受け取る。</summary>
    public static nint Query(Point point)
    {
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!,
            [Argument, point.X.ToString(CultureInfo.InvariantCulture), point.Y.ToString(CultureInfo.InvariantCulture)])
        {
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("子プロセスを起動できない。");
        var output = child.StandardOutput.ReadToEndAsync();
        // 子の WindowFromPoint は WM_NCHITTEST を送ってくるので、待つあいだもメッセージを処理する。
        while (!child.WaitForExit(5))
        {
            OverlayWindow.PumpMessages();
        }

        return nint.Parse(output.GetAwaiter().GetResult(), CultureInfo.InvariantCulture);
    }
}
