#!/usr/bin/env bash
# 使い方: .claude/codex/run-codex-exec.sh <worktree> <prompt.md> <出力フォルダ> [effort]
# 旧体制互換・予備。通常実装は Claude Haiku（Orca ワーカーまたは `run-haiku-exec.sh`）、敵対的レビューは `run-codex-review.sh`（2026 年 12 月中旬の ChatGPT 契約終了後は Neon）を使う。
# 統括（Neon）がヘッドレス実行するときに使う。人の操作なしで最後まで動かす (承認は求めない。サンドボックスの中だけで書く)。
# 終了コード: 2 引数・作業フォルダ・プロンプトの不備、または $P が出力先のファイルと同じ（codex は呼ばない） / それ以外は codex の終了コード。
set -u
W="${1:-}"; P="${2:-}"; OUT="${3:-}"; EFFORT="${4:-high}"
CODEX="${CODEX:-codex}"
HERE="$(cd "$(dirname "$0")" && pwd)"
# ネイティブの Windows バイナリ (codex・powershell) に渡すパスを Windows 形式にする
winpath() { cygpath -w "$1" 2>/dev/null || printf '%s' "$1"; }
if [ -z "$W" ] || [ -z "$P" ] || [ -z "$OUT" ]; then
  echo "使い方: $0 <worktree> <prompt.md> <出力フォルダ> [effort]" >&2; exit 2
fi
[ -d "$W" ] || { echo "worktree が無い: $W" >&2; exit 2; }
[ -s "$P" ] || { echo "プロンプトが無い、または空: $P" >&2; exit 2; }
P="$(cd "$(dirname "$P")" && pwd)/$(basename "$P")"
mkdir -p "$OUT" && OUT="$(cd "$OUT" && pwd)" || { echo "出力フォルダを作れない: $OUT" >&2; exit 2; }
# 入力が出力先のファイルだと、消すときや下のリダイレクトで入力が壊れる。何も消さずに止める
for o in last.json events.jsonl stderr.log; do
  if [ -e "$OUT/$o" ] && [ "$P" -ef "$OUT/$o" ]; then
    echo "プロンプトが出力先の $o と同じファイル。何も消さずに止める" >&2; exit 2
  fi
done
# 古い計画を残さない (失敗したときに前回の last.json を読まないように)
rm -f "$OUT/last.json"
start=$(date +%s)
# dotnet の初回の案内とテレメトリを止める (サンドボックスの外の ~/.dotnet に書かせないため)
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
# 設定は -c で明示する (--ignore-user-config で ~/.codex/config.toml を読まず、ブラウザ操作の MCP なども立てない。ログインはそのまま使う)
"$CODEX" exec --ignore-user-config \
  -m "${MODEL:-gpt-6.2-sol}" -c model_reasoning_effort="$EFFORT" \
  -c approval_policy="never" \
  -c 'project_doc_fallback_filenames=["CLAUDE.md"]' \
  -c windows.sandbox=mxc \
  -s workspace-write -C "$(winpath "$W")" \
  --output-schema "$(winpath "$HERE/commit-plan.schema.json")" \
  -o "$(winpath "$OUT/last.json")" --json \
  - < "$P" > "$OUT/events.jsonl" 2> "$OUT/stderr.log"
code=$?
echo "exit=$code sec=$(( $(date +%s) - start ))"
# worktree を参照して残ったプロセスの数 (0 であるはず)。パスは環境変数で渡す
SNAPWELL_WT="$(winpath "$W")" powershell.exe -NoProfile -Command "(Get-CimInstance Win32_Process | Where-Object { @('codex.exe','dotnet.exe','MSBuild.exe','VBCSCompiler.exe','testhost.exe') -contains \$_.Name -and \$_.CommandLine -and \$_.CommandLine.IndexOf(\$env:SNAPWELL_WT, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 }).Count" | tr -d '\r' | sed 's/^/leftover=/'
exit $code
