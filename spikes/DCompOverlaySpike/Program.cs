using System.Globalization;
using System.Text;

namespace DCompOverlaySpike;

internal static class Program
{
    private const string Usage = """
        DCompOverlaySpike [--verify] [--warp] [--full] [--no-layered] [--no-shadow]
        DCompOverlaySpike --preview [seconds] [--warp] [--full] [--no-layered] [--no-shadow]

          --verify      自動検証 (既定)。全項目が通れば終了コード 0、失敗があれば 1
          --preview     指定した秒数 (既定 3) だけ、ばねで動くプレビューを表示する
          --warp        WARP (ソフトウェア描画) を使う
          --full        作業領域の全体を覆う。既定は左半分
          --no-layered  WS_EX_LAYERED を付けない (クリック透過の比較用)
          --no-shadow   影を描かない (WARP の負荷の比較用)
        """;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var preview = false;
        double seconds = 3;
        var options = new OverlayOptions(Warp: false, Full: false, Layered: true, Shadow: true);
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--verify":
                    break;
                case "--warp":
                    options = options with { Warp = true };
                    break;
                case "--full":
                    options = options with { Full = true };
                    break;
                case "--no-layered":
                    options = options with { Layered = false };
                    break;
                case "--no-shadow":
                    options = options with { Shadow = false };
                    break;
                case "--preview":
                    preview = true;
                    if (index + 1 < args.Length && double.TryParse(args[index + 1], CultureInfo.InvariantCulture,
                        out var value) && double.IsFinite(value) && value > 0)
                    {
                        seconds = value;
                        index++;
                    }

                    break;
                case HitTestProbe.Argument when args.Length == 3:
                    return HitTestProbe.RunChild(args[1], args[2]);
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            Console.Error.WriteLine("Windows 11 が必要。");
            return 2;
        }

        return preview ? OverlayRun.Preview(options, seconds) : OverlayRun.Verify(options);
    }
}
