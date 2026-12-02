#!/usr/bin/env bash
# 使い方: .claude/codex/run-codex-review.sh <worktree> <base-ref> <出力フォルダ> [focus.md] [effort]
# GPT6.2 Sol による read-only 敵対的レビュー。2026 年 12 月中旬の ChatGPT 契約終了後は使用せず、Neon がレビューを引き継ぐ。
# 対象は <base-ref>...HEAD の差分（確定したコミット ID の間）。結果は出力フォルダの review.md（最後の応答）と events.jsonl。
# 統括（Neon）がヘッドレス実行するときに使う。
# 終了コード: 0 成功 / 2 引数・作業ツリー・base-ref・焦点ファイルの不備（codex は呼ばない） / 5 codex は 0 で終わったが review.md が無い・空 / それ以外は codex の終了コード（review.md は作らない）。
set -u
W="${1:-}"; BASE="${2:-}"; OUT="${3:-}"; FOCUS="${4:-}"; EFFORT="${5:-high}"
CODEX="${CODEX:-codex}"
MODEL="${MODEL:-gpt-6.2-sol}"
# ネイティブの Windows バイナリ (git・codex・powershell 以外も) に渡すパスを Windows 形式にする
winpath() { cygpath -w "$1" 2>/dev/null || printf '%s' "$1"; }
if [ -z "$W" ] || [ -z "$BASE" ] || [ -z "$OUT" ]; then
  echo "使い方: $0 <worktree> <base-ref> <出力フォルダ> [focus.md] [effort]" >&2; exit 2
fi
# cd の前に、作業ツリー・base-ref・焦点ファイルを確かめ、パスを絶対パスにする
[ -d "$W" ] || { echo "worktree が無い: $W" >&2; exit 2; }
W="$(cd "$W" && pwd)"
W_WIN="$(winpath "$W")"
# 作業ツリーのルートかを確かめる。.git ディレクトリ自体は弾く
[ "$(git -C "$W_WIN" rev-parse --is-inside-work-tree 2>/dev/null)" = "true" ] || { echo "Git の作業ツリーではない: $W" >&2; exit 2; }
HEAD_SHA="$(git -C "$W_WIN" rev-parse --verify "HEAD^{commit}" 2>/dev/null)" || { echo "HEAD が無い" >&2; exit 2; }
BASE_SHA="$(git -C "$W_WIN" rev-parse --verify "${BASE}^{commit}" 2>/dev/null)" || { echo "base-ref が無い: $BASE" >&2; exit 2; }
git -C "$W_WIN" merge-base "$BASE_SHA" "$HEAD_SHA" >/dev/null 2>&1 || { echo "base-ref と HEAD に共通の祖先が無い: $BASE" >&2; exit 2; }
if [ -n "$FOCUS" ]; then
  [ -r "$FOCUS" ] && [ -s "$FOCUS" ] || { echo "焦点ファイルが読めない、または空: $FOCUS" >&2; exit 2; }
  FOCUS="$(cd "$(dirname "$FOCUS")" && pwd)/$(basename "$FOCUS")"
fi
mkdir -p "$OUT" && OUT="$(cd "$OUT" && pwd)" || { echo "出力フォルダを作れない: $OUT" >&2; exit 2; }
# 焦点ファイルが出力先のファイルだと、書き出しで入力が壊れる。何も消さずに止める
if [ -n "$FOCUS" ]; then
  for o in review.md review-prompt.md events.jsonl stderr.log; do
    if [ -e "$OUT/$o" ] && [ "$FOCUS" -ef "$OUT/$o" ]; then
      echo "焦点ファイルが出力先の $o と同じファイル。何も消さずに止める" >&2; exit 2
    fi
  done
fi
rm -f "$OUT/review.md"
cat > "$OUT/review-prompt.md" <<EOF
あなたは Snapwell（Windows 11 のウィンドウマネージャー）の差分を、敵対的に点検するレビュアーです。
比較範囲: ${BASE} (${BASE_SHA}) ... HEAD (${HEAD_SHA})
対象は上の 2 つのコミットの間の差分です（git diff ${BASE_SHA}...${HEAD_SHA} で見る）。

点検の方針:
- まず CLAUDE.md の「守ること」と「コードとコメントの書き方」を読み、それに反するところを厳しく探す。
- 実装の境界・競合（同時に動く処理、スレッド）、回帰（既存の振る舞いが変わっていないか）、セキュリティ、Win32・WinUI の制約（DPI、DWM、低レベルフックのタイムアウト、XAML の読み込み）を重点的に見る。
- 指摘ごとに、「マージを止めるもの（ブロッカー）」か「後回しでよいもの」かを明記する。どちらか分からないものは、その理由を書く。
- 指摘には、ファイルと行、起きうること、確かめ方を書く。根拠のない推測は書かない。
- ファイルは変更しない（読み取りだけをする）。
- 最後の応答は、日本語で、指摘の一覧（ブロッカー、後回し）を書く。指摘が無ければ、その旨を 1 行で書く。
EOF
if [ -n "$FOCUS" ]; then
  { printf '\n【今回の焦点】\n'; cat "$FOCUS"; } >> "$OUT/review-prompt.md" || { echo "焦点ファイルを追記できない" >&2; exit 2; }
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
start=$(date +%s)
"$CODEX" exec --ignore-user-config -m "$MODEL" -c model_reasoning_effort="$EFFORT" -c approval_policy="never" -c 'project_doc_fallback_filenames=["CLAUDE.md"]' -c windows.sandbox=mxc -s read-only -C "$W_WIN" -o "$(winpath "$OUT/review.md")" --json - < "$OUT/review-prompt.md" > "$OUT/events.jsonl" 2> "$OUT/stderr.log"
code=$?
# 失敗したときは部分的な review.md を残さない。0 で終わって結果が空のときだけ 5 にする
if [ "$code" -ne 0 ]; then
  rm -f "$OUT/review.md"
elif [ ! -s "$OUT/review.md" ]; then
  echo "codex は 0 で終わったが review.md が無い、または空" >&2
  code=5
fi
echo "exit=$code sec=$(( $(date +%s) - start ))"
# worktree を参照して残ったプロセスの数 (0 であるはず)。パスは環境変数で渡す
SNAPWELL_WT="$W_WIN" powershell.exe -NoProfile -Command "(Get-CimInstance Win32_Process | Where-Object { @('codex.exe','dotnet.exe','MSBuild.exe','VBCSCompiler.exe','testhost.exe') -contains \$_.Name -and \$_.CommandLine -and \$_.CommandLine.IndexOf(\$env:SNAPWELL_WT, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 }).Count" | tr -d '\r' | sed 's/^/leftover=/'
exit $code
