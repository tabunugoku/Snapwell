using System.Diagnostics;

namespace DCompOverlaySpike;

/// <summary>検証の合否とメモリーの記録を集め、Markdown の表で出す。</summary>
internal sealed class Report
{
    private readonly List<(string Name, bool? Passed, string Detail)> _checks = [];
    private readonly List<(string Name, long Private, long WorkingSet, ulong? Video)> _memory = [];

    /// <summary>検証の結果を記録する。前提が崩れて判定できないときは <c>null</c> を渡す。合格には数えない。</summary>
    public void Check(string name, bool? passed, string detail) => _checks.Add((name, passed, detail));

    /// <summary>現在のプロセスのメモリーを記録する。GPU の値はデバイスがあるときだけ渡す。</summary>
    public void AddMemory(string name, ulong? video)
    {
        // Process は値を保持するので、毎回取り直す。
        using var process = Process.GetCurrentProcess();
        _memory.Add((name, process.PrivateMemorySize64, process.WorkingSet64, video));
    }

    public void Print(string environment)
    {
        Console.WriteLine(environment);
        Console.WriteLine("\n| 検証 | 結果 | 詳細 |\n|---|---|---|");
        foreach (var (name, passed, detail) in _checks)
        {
            var verdict = passed switch { true => "OK", false => "NG", null => "判定不能" };
            Console.WriteLine($"| {name} | {verdict} | {detail} |");
        }

        Console.WriteLine("\n| メモリー (MB) | Private | WS | GPU |\n|---|---|---|---|");
        foreach (var (name, privateBytes, workingSet, video) in _memory)
        {
            var gpu = video is { } bytes ? Megabytes(bytes) : "—";
            Console.WriteLine($"| {name} | {Megabytes(privateBytes)} | {Megabytes(workingSet)} | {gpu} |");
        }
    }

    public void PrintTimings(IReadOnlyList<(string Name, List<double> Values)> timings)
    {
        Console.WriteLine("\n| 1 フレーム (ms) | 中央値 | p95 | 最大 |\n|---|---|---|---|");
        foreach (var (name, values) in timings)
        {
            // 中断した測定は値を出さない。
            if (values.Count == 0)
            {
                Console.WriteLine($"| {name.Trim()} | — | — | — |");
                continue;
            }

            Console.WriteLine($"| {name.Trim()} | {Percentile(values, 0.5):F2} | " +
                $"{Percentile(values, 0.95):F2} | {values.Max():F2} |");
        }
    }

    /// <summary>全体の合否を出す。</summary>
    public bool Conclude()
    {
        var failed = _checks.Count(check => check.Passed != true);
        Console.WriteLine(failed == 0
            ? $"\n結果: 全 {_checks.Count} 項目 OK"
            : $"\n結果: {_checks.Count} 項目のうち {failed} 項目が NG または判定不能");
        return failed == 0;
    }

    /// <summary>最近傍順位法の百分位。p95 は、95% の標本が収まる最小の実測値になる。</summary>
    public static double Percentile(IEnumerable<double> values, double ratio)
    {
        var sorted = values.Order().ToArray();
        return sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * ratio) - 1, 0, sorted.Length - 1)];
    }

    private static string Megabytes(double bytes) => (bytes / (1024 * 1024)).ToString("F1");
}
