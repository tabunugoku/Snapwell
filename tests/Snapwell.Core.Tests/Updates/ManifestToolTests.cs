using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Snapwell.Core.Updates;

namespace Snapwell.Core.Tests.Updates;

/// <summary>ManifestTool の generate を CLI の入口から呼び、BOM・要約の検証と出力の扱いを確かめる。</summary>
public sealed class ManifestToolTests
{
    private const string Version = "1.2.3";
    private static readonly string[] _languages = ["ja", "en", "zh-Hans", "zh-Hant"];
    private static readonly byte[] _utf8Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>BOM 付きの 4 言語の要約から latest.json を作り、4 言語すべてが読み戻せることを確かめる。</summary>
    [Fact]
    public void GenerateAcceptsUtf8BomAndWritesEveryLanguageSummary()
    {
        WithWorkspace(workspace =>
        {
            CreateDist(workspace);
            var error = new StringWriter();

            var exitCode = Generate(workspace, SummaryJson(FullSummary(), bom: true), error);

            Assert.Equal(0, exitCode);
            Assert.Equal(string.Empty, error.ToString());
            var result = UpdateManifestParser.Parse(File.ReadAllBytes(OutputPath(workspace)));
            Assert.True(result.IsSuccess, result.Error);
            foreach (var language in _languages)
            {
                Assert.Equal($"summary {language}", result.Manifest!.Summary[language]);
            }
        });
    }

    /// <summary>4 言語のどれかが欠けたり null や空白だけだったりすると失敗し、出力ファイルを作らない。</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("blank")]
    public void GenerateRejectsMissingNullOrBlankLanguageWithoutWritingOutput(string kind)
    {
        WithWorkspace(workspace =>
        {
            CreateDist(workspace);
            var summary = FullSummary();
            switch (kind)
            {
                case "missing":
                    summary.Remove("zh-Hant");
                    break;
                case "null":
                    summary["zh-Hant"] = null;
                    break;
                default:
                    summary["zh-Hant"] = "   ";
                    break;
            }
            var error = new StringWriter();

            var exitCode = Generate(workspace, SummaryJson(summary, bom: false), error);

            Assert.Equal(1, exitCode);
            Assert.Contains("zh-Hant", error.ToString());
            Assert.False(File.Exists(OutputPath(workspace)));
        });
    }

    /// <summary>ルートが配列や null のときは、明確な理由で失敗し出力ファイルを作らない。</summary>
    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    public void GenerateRejectsNonObjectRootWithoutWritingOutput(string json)
    {
        WithWorkspace(workspace =>
        {
            CreateDist(workspace);
            var error = new StringWriter();

            var exitCode = Generate(workspace, Encoding.UTF8.GetBytes(json), error);

            Assert.Equal(1, exitCode);
            Assert.Contains("root must be a JSON object", error.ToString());
            Assert.False(File.Exists(OutputPath(workspace)));
        });
    }

    private static int Generate(string workspace, byte[] summaryBytes, TextWriter error)
    {
        var summaryPath = Path.Combine(workspace, "summary.json");
        File.WriteAllBytes(summaryPath, summaryBytes);
        return ManifestTool.Program.Run(
        [
            "generate", "--version", Version, "--tag", $"v{Version}", "--repo", "example/snapwell",
            "--dist", Path.Combine(workspace, "dist"), "--summary", summaryPath,
            "--out", OutputPath(workspace), "--published-at", "2026-12-01T00:00:00Z",
        ], error);
    }

    private static string OutputPath(string workspace) => Path.Combine(workspace, "latest.json");

    private static Dictionary<string, string?> FullSummary() =>
        _languages.ToDictionary(language => language, language => (string?)$"summary {language}");

    private static byte[] SummaryJson(Dictionary<string, string?> summary, bool bom)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["summary"] = summary,
            ["minimumSupported"] = null,
        });
        return bom ? [.. _utf8Bom, .. json] : json;
    }

    /// <summary>win-x64 と win-arm64 のダミー zip と、その SHA256 ファイルを作る。</summary>
    private static void CreateDist(string workspace)
    {
        var dist = Path.Combine(workspace, "dist");
        Directory.CreateDirectory(dist);
        foreach (var rid in new[] { "win-x64", "win-arm64" })
        {
            var zip = Path.Combine(dist, $"Snapwell-{Version}-{rid}.zip");
            var bytes = Encoding.UTF8.GetBytes($"dummy package {rid}");
            File.WriteAllBytes(zip, bytes);
            File.WriteAllText(zip + ".sha256",
                $"{Convert.ToHexStringLower(SHA256.HashData(bytes))}  {Path.GetFileName(zip)}\n");
        }
    }

    /// <summary>一時フォルダを作って使い、テストの成否によらず必ず削除する。</summary>
    private static void WithWorkspace(Action<string> test)
    {
        var workspace = Path.Combine(Path.GetTempPath(), $"snapwell-manifest-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        try
        {
            test(workspace);
        }
        finally
        {
            if (Directory.Exists(workspace)) { Directory.Delete(workspace, recursive: true); }
        }
    }
}
