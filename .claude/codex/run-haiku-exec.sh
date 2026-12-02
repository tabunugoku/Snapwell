#!/usr/bin/env bash
# 使い方: .claude/codex/run-haiku-exec.sh <worktree> <prompt.md> <出力フォルダ> [model]
# 実装役 Claude Haiku（claude -p のヘッドレス）に、プロンプトを 1 回渡して実行する。
# 統括（Neon）がヘッドレス実行するときに使う。禁止は次の 3 つで担保する（Windows ネイティブの Claude Code に OS のサンドボックスは無い）:
#   1. プロンプトでの明示禁止、2. --disallowedTools（claude -p はユーザー設定も読むため、それに上書きされうる）、
#   3. リポジトリの .claude/settings.json の最小許可。実行後は Neon が git status・git diff・git log で確かめる。
# 出力: 出力フォルダの result.json（CLI の応答）、last.json（コミット計画。成功のときだけ）、stderr.log、prompt.md（今回のプロンプトの写し）。
# 終了コード: 0 成功 / 2 引数・プロンプトの不備（claude は呼ばない） / 4 応答が読めない / 5 structured_output がコミット計画の形を満たさない / 6 is_error または subtype が success でない / それ以外は claude の終了コード（claude が非 0 のときは last.json を作らない）。
set -u
W="${1:-}"; P="${2:-}"; OUT="${3:-}"; MODEL="${4:-claude-haiku-5-5}"
CLAUDE="${CLAUDE:-claude}"
HERE="$(cd "$(dirname "$0")" && pwd)"
# ネイティブの Windows バイナリ (node・claude) に渡すパスを Windows 形式にする (Git Bash の /c/... のままだと読めないため)
winpath() { cygpath -w "$1" 2>/dev/null || printf '%s' "$1"; }
if [ -z "$W" ] || [ -z "$P" ] || [ -z "$OUT" ]; then
  echo "使い方: $0 <worktree> <prompt.md> <出力フォルダ> [model]" >&2; exit 2
fi
# cd の前に、worktree・プロンプトを確かめ、パスを絶対パスにする
[ -d "$W" ] || { echo "worktree が無い: $W" >&2; exit 2; }
[ -s "$P" ] || { echo "プロンプトが無い、または空: $P" >&2; exit 2; }
W="$(cd "$W" && pwd)"
P="$(cd "$(dirname "$P")" && pwd)/$(basename "$P")"
mkdir -p "$OUT" && OUT="$(cd "$OUT" && pwd)" || { echo "出力フォルダを作れない: $OUT" >&2; exit 2; }
# 入力が出力先の結果ファイルだと、消すときに入力も消える。何も消さずに止める
for o in result.json last.json stderr.log; do
  if [ -e "$OUT/$o" ] && [ "$P" -ef "$OUT/$o" ]; then
    echo "プロンプトが出力先の $o と同じファイル。何も消さずに止める" >&2; exit 2
  fi
done
# 古い結果を残さず、今回のプロンプトを出力フォルダに写してから渡す。プロンプトが prompt.md 自身なら写さない
rm -f "$OUT/result.json" "$OUT/last.json"
if ! [ "$P" -ef "$OUT/prompt.md" ]; then
  cp "$P" "$OUT/prompt.md" || { echo "プロンプトを写せない" >&2; exit 2; }
fi
SCHEMA="$(cat "$HERE/commit-plan.schema.json")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
start=$(date +%s)
(cd "$W" && "$CLAUDE" -p --model "$MODEL" --permission-mode acceptEdits \
  --disallowedTools "Bash(git *)" "Bash(gh *)" "Bash(node .claude/codex/apply-commit-plan*)" "PowerShell" \
  --output-format json --json-schema "$SCHEMA" < "$OUT/prompt.md") > "$OUT/result.json" 2> "$OUT/stderr.log"
code=$?
# 応答を読み、成功と判定できて形も満たすときだけコミット計画を last.json に書く。claude が非 0 のときは要約だけ出す
node -e '
const fs = require("fs");
const dir = process.argv[1];
const cliFailed = process.argv[2] !== "0";
let r;
try { r = JSON.parse(fs.readFileSync(dir + "/result.json", "utf8")); } catch (e) { r = undefined; }
const isObj = (v) => v !== null && typeof v === "object" && !Array.isArray(v);
const str = (v) => typeof v === "string";
const isStatus = (v) => v === "pass" || v === "fail" || v === "not_run";
// commit-plan.schema.json の必須構造を確かめる
const validPlan = (o) => {
  if (!isObj(o) || !Array.isArray(o.items) || !Array.isArray(o.shared_files)) return false;
  const itemsOk = o.items.every((it) => isObj(it) && str(it.id) && str(it.message) && it.message.trim().length > 0
    && Array.isArray(it.files) && it.files.every((f) => str(f) && f.length > 0)
    && typeof it.tests_failed_before_fix === "boolean");
  if (!itemsOk) return false;
  const c = o.checks;
  if (!isObj(c) || !isStatus(c.build_x64) || !isStatus(c.build_arm64) || !isStatus(c.test) || !isStatus(c.format)
    || !str(c.test_summary)) return false;
  return Array.isArray(o.notes) && Array.isArray(o.manual_test);
};
if (!isObj(r)) {
  console.log("result=unparsable");
  if (!cliFailed) process.exitCode = 4;
} else {
  console.log("subtype=" + r.subtype + " is_error=" + r.is_error + " duration_ms=" + r.duration_ms + " num_turns=" + r.num_turns);
  if (cliFailed) {
    console.log("claude が非 0 で終了したので last.json は作らない");
  } else if (!(r.is_error === false && r.subtype === "success")) {
    process.exitCode = 6;
  } else if (!validPlan(r.structured_output)) {
    console.log("last.json=invalid"); process.exitCode = 5;
  } else {
    fs.writeFileSync(dir + "/last.json", JSON.stringify(r.structured_output, null, 2) + "\n");
    console.log("last.json=written");
  }
}
' "$(winpath "$OUT")" "$code"
rc=$?
if [ "$code" -eq 0 ] && [ "$rc" -ne 0 ]; then code=$rc; fi
echo "exit=$code sec=$(( $(date +%s) - start ))"
# worktree を参照して残ったプロセスの数 (0 であるはず)。パスは環境変数で渡し、PowerShell の文字列に埋め込まない
SNAPWELL_WT="$(winpath "$W")" powershell.exe -NoProfile -Command "(Get-CimInstance Win32_Process | Where-Object { @('claude.exe','dotnet.exe','MSBuild.exe','VBCSCompiler.exe','testhost.exe') -contains \$_.Name -and \$_.CommandLine -and \$_.CommandLine.IndexOf(\$env:SNAPWELL_WT, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 }).Count" | tr -d '\r' | sed 's/^/leftover=/'
exit $code
