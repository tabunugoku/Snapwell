#!/usr/bin/env bash
# 使い方: bash .claude/codex/check-scripts.sh
# apply-commit-plan.mjs・run-agy-exec.sh・run-haiku-exec.sh・run-codex-review.sh の回帰確認。一時フォルダの中だけで動かし、実際の agy・claude・codex は呼ばない。
set -u
HERE="$(cd "$(dirname "$0")" && pwd)"
T="$(mktemp -d)"
trap 'rm -rf "$T"' EXIT
fail=0
ok() { echo "ok   $1"; }
ng() { echo "FAIL $1"; fail=1; }

# 偽のコマンドが残した記録を、テストの前に消す (前回の結果を再利用しないため)
ARGS_FILE="$T/args.txt"; HARGS_FILE="$T/hargs.txt"; HPROMPT_FILE="$T/hprompt.txt"
CARGS_FILE="$T/cargs.txt"; CPROMPT_FILE="$T/cprompt.txt"
export ARGS_FILE HARGS_FILE HPROMPT_FILE CARGS_FILE CPROMPT_FILE
clear_captures() { rm -f "$ARGS_FILE" "$HARGS_FILE" "$HPROMPT_FILE" "$CARGS_FILE" "$CPROMPT_FILE"; }

# 一時のリポジトリを作る (コミット 1 つと、未追跡の x.txt)
mkrepo() {
  git init -q "$1" && git -C "$1" config user.email t@example.com && git -C "$1" config user.name t
  echo base > "$1/base.txt" && git -C "$1" add base.txt && git -C "$1" commit -q -m base
  echo x > "$1/x.txt"
}

# --- apply-commit-plan: ステージ済みの変更は何も変えずに止める ---
R="$T/repo"
git init -q "$R" && git -C "$R" config user.email t@example.com && git -C "$R" config user.name t
echo base > "$R/base.txt" && git -C "$R" add base.txt && git -C "$R" commit -q -m base
echo a > "$R/a.txt"; echo b > "$R/b.txt"
git -C "$R" add b.txt
cat > "$T/plan.json" <<'JSON'
{"shared_files":[],"items":[{"id":"A","message":"add a","files":["a.txt"]},{"id":"B","message":"add b","files":["b.txt"]}]}
JSON
before="$(git -C "$R" rev-parse HEAD)"
node "$HERE/apply-commit-plan.mjs" "$R" "$T/plan.json" >/dev/null 2>&1; code=$?
{ [ $code -eq 4 ] && [ "$(git -C "$R" rev-parse HEAD)" = "$before" ]; } \
  && ok "staged later item: stopped without committing" || ng "staged later item (exit=$code)"

# shared_files が空でも、複数の項目に同じファイルがある計画は、dry-run も含めて何も変えずに止める
echo c > "$R/common.txt"; echo a2 > "$R/a2.txt"; echo b2 > "$R/b2.txt"
cat > "$T/dup.json" <<'JSON'
{"shared_files":[],"items":[{"id":"A","message":"a","files":["common.txt","a2.txt"]},{"id":"B","message":"b","files":["common.txt","b2.txt"]}]}
JSON
git -C "$R" restore --staged b.txt
before="$(git -C "$R" rev-parse HEAD)"
node "$HERE/apply-commit-plan.mjs" "$R" "$T/dup.json" --dry-run >/dev/null 2>&1; dcode=$?
node "$HERE/apply-commit-plan.mjs" "$R" "$T/dup.json" >/dev/null 2>&1; code=$?
{ [ $dcode -eq 6 ] && [ $code -eq 6 ] && [ "$(git -C "$R" rev-parse HEAD)" = "$before" ] \
  && [ -z "$(git -C "$R" diff --cached --name-only)" ]; } \
  && ok "duplicate path across items: rejected (dry-run too)" || ng "duplicate path (dry-run=$dcode, run=$code)"
rm -f "$R/common.txt" "$R/a2.txt" "$R/b2.txt"

# ステージが空なら、項目ごとに自分のファイルだけがコミットされる
node "$HERE/apply-commit-plan.mjs" "$R" "$T/plan.json" >/dev/null 2>&1; code=$?
{ [ $code -eq 0 ] && [ "$(git -C "$R" show --name-only --format= HEAD~1)" = "a.txt" ] \
  && [ "$(git -C "$R" show --name-only --format= HEAD)" = "b.txt" ]; } \
  && ok "clean index: one file per commit" || ng "clean index (exit=$code)"

# 不明なフラグ (--dryrun の誤記) は、実コミットせずに exit 2 で止める
R4="$T/typo"; mkrepo "$R4"
printf '%s' '{"shared_files":[],"items":[{"id":"A","message":"add x","files":["x.txt"]}]}' > "$T/x-plan.json"
before="$(git -C "$R4" rev-parse HEAD)"
node "$HERE/apply-commit-plan.mjs" "$R4" "$T/x-plan.json" --dryrun >/dev/null 2>&1; code=$?
{ [ $code -eq 2 ] && [ "$(git -C "$R4" rev-parse HEAD)" = "$before" ] && [ -n "$(git -C "$R4" status --porcelain)" ]; } \
  && ok "unknown flag --dryrun: exit 2, nothing committed" || ng "unknown flag (exit=$code)"

# 計画にあるが実変更が無いパスは、dry-run も本番も exit 7 で、1 件もコミットしない
R5="$T/ghost"; mkrepo "$R5"
printf '%s' '{"shared_files":[],"items":[{"id":"A","message":"add x","files":["x.txt"]},{"id":"B","message":"ghost","files":["ghost.txt"]}]}' > "$T/ghost-plan.json"
before="$(git -C "$R5" rev-parse HEAD)"
node "$HERE/apply-commit-plan.mjs" "$R5" "$T/ghost-plan.json" --dry-run >/dev/null 2>&1; dcode=$?
node "$HERE/apply-commit-plan.mjs" "$R5" "$T/ghost-plan.json" >/dev/null 2>&1; code=$?
{ [ $dcode -eq 7 ] && [ $code -eq 7 ] && [ "$(git -C "$R5" rev-parse HEAD)" = "$before" ]; } \
  && ok "planned path with no change: exit 7 (dry-run and live), nothing committed" || ng "planned but unchanged (dry-run=$dcode, run=$code)"

# --- apply-commit-plan: Co-Authored-By の既定と CO_AUTHOR=none ---
R2="$T/trailer-default"; mkrepo "$R2"
env -u CO_AUTHOR node "$HERE/apply-commit-plan.mjs" "$R2" "$T/x-plan.json" >/dev/null 2>&1; code=$?
{ [ $code -eq 0 ] && git -C "$R2" log -1 --format=%B | grep -qF 'Co-Authored-By: Gemini 4 Neon <noreply@google.com>'; } \
  && ok "commit trailer: default is Gemini 4 Neon" || ng "commit trailer default (exit=$code)"
R3="$T/trailer-none"; mkrepo "$R3"
CO_AUTHOR=none node "$HERE/apply-commit-plan.mjs" "$R3" "$T/x-plan.json" >/dev/null 2>&1; code=$?
{ [ $code -eq 0 ] && ! git -C "$R3" log -1 --format=%B | grep -qF 'Co-Authored-By:'; } \
  && ok "commit trailer: CO_AUTHOR=none adds no trailer" || ng "commit trailer none (exit=$code)"

# --- run-agy-exec: 偽の agy で、相対の出力先と model の省略を確かめる ---
FAKE="$T/fake-agy.sh"
cat > "$FAKE" <<'SH'
#!/usr/bin/env bash
# 受け取った -p と --model を args.txt に残し、最小の成功結果を返す
prompt=""; model=""
while [ $# -gt 0 ]; do
  case "$1" in -p) prompt="$2"; shift 2;; --model) model="$2"; shift 2;; *) shift;; esac
done
printf '%s\n%s\n' "$model" "$prompt" > "$ARGS_FILE"
echo '{"status":"SUCCESS","structured_output":{"items":[]}}'
SH
chmod +x "$FAKE"
echo "TASK-MARKER" > "$T/p.md"
mkdir -p "$T/caller" "$T/work"
clear_captures
(cd "$T/caller" && AGY="$FAKE" bash "$HERE/run-agy-exec.sh" "$T/work" "$T/p.md" out) >/dev/null 2>&1
[ "$(sed -n 1p "$ARGS_FILE")" = "gemini-3.8-flash-high" ] \
  && ok "model omitted: Flash is the default" || ng "model default: $(sed -n 1p "$ARGS_FILE")"
grep -q "TASK-MARKER" "$ARGS_FILE" \
  && ok "relative output folder: prompt reaches agy" || ng "relative output folder: prompt missing"

# 古い prompt.md が残っていても、今回のプロンプトが渡る
echo "OLD-PROMPT" > "$T/caller/out/prompt.md"
clear_captures
(cd "$T/caller" && AGY="$FAKE" bash "$HERE/run-agy-exec.sh" "$T/work" "$T/p.md" out) >/dev/null 2>&1
{ grep -q "TASK-MARKER" "$ARGS_FILE" && ! grep -q "OLD-PROMPT" "$ARGS_FILE"; } \
  && ok "stale prompt.md is not used" || ng "stale prompt.md was used"

# プロンプトの元ファイルが無ければ、agy を呼ばずに止める
clear_captures
(cd "$T/caller" && AGY="$FAKE" bash "$HERE/run-agy-exec.sh" "$T/work" "$T/missing.md" out) >/dev/null 2>&1; code=$?
{ [ $code -ne 0 ] && [ ! -e "$ARGS_FILE" ]; } && ok "missing prompt: aborted" || ng "missing prompt (exit=$code)"

# --- run-haiku-exec: 偽の claude。FAKE_MODE で応答を変える ---
HFAKE="$T/fake-claude.sh"
cat > "$HFAKE" <<'SH'
#!/usr/bin/env bash
# 受け取った引数を HARGS_FILE に、stdin を HPROMPT_FILE に残す。FAKE_MODE で応答を変える
printf '%s\n' "$@" > "$HARGS_FILE"
cat > "$HPROMPT_FILE"
# 成功の応答は commit-plan.schema.json の必須構造を満たす
plan='{"items":[{"id":"A","message":"Core: add x","files":["x.txt"],"tests_failed_before_fix":true}],"shared_files":[],"checks":{"build_x64":"pass","build_arm64":"pass","test":"not_run","format":"not_run","test_summary":"not run"},"notes":[],"manual_test":[]}'
ok_json="{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"duration_ms\":5,\"num_turns\":1,\"structured_output\":$plan}"
case "${FAKE_MODE:-ok}" in
  noschema) echo '{"type":"result","subtype":"success","is_error":false,"duration_ms":5,"num_turns":1}' ;;
  null) echo 'null' ;;
  iserror) echo '{"type":"result","subtype":"error_max_turns","is_error":true,"duration_ms":5,"num_turns":1,"structured_output":{"items":[]}}' ;;
  exit13) echo "$ok_json"; exit 13 ;;
  badplan) echo "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"duration_ms\":5,\"num_turns\":1,\"structured_output\":{\"items\":[null],\"shared_files\":[],\"checks\":{\"build_x64\":\"pass\",\"build_arm64\":\"pass\",\"test\":\"not_run\",\"format\":\"not_run\",\"test_summary\":\"x\"},\"notes\":[],\"manual_test\":[]}}" ;;
  nosubtype) echo "{\"type\":\"result\",\"is_error\":false,\"duration_ms\":5,\"num_turns\":1,\"structured_output\":$plan}" ;;
  *) echo "$ok_json" ;;
esac
SH
chmod +x "$HFAKE"
mkdir -p "$T/hwork" "$T/hcaller"
echo "TASK-MARKER" > "$T/hp.md"
clear_captures
(cd "$T/hcaller" && CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/hp.md" hout) >/dev/null 2>&1; code=$?
[ "$(grep -A1 -x -- '--model' "$HARGS_FILE" | tail -1)" = "claude-haiku-5-5" ] \
  && ok "haiku model omitted: claude-haiku-5-5 is the default" || ng "haiku model default"
{ grep -q "TASK-MARKER" "$HPROMPT_FILE" && [ -s "$T/hcaller/hout/last.json" ] && [ $code -eq 0 ]; } \
  && ok "haiku relative output folder: prompt reaches claude, last.json written" || ng "haiku relative output (exit=$code)"

# 古い prompt.md が残っていても、今回のプロンプトが渡る
echo "OLD-PROMPT" > "$T/hcaller/hout/prompt.md"
clear_captures
(cd "$T/hcaller" && CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/hp.md" hout) >/dev/null 2>&1
{ grep -q "TASK-MARKER" "$HPROMPT_FILE" && ! grep -q "OLD-PROMPT" "$HPROMPT_FILE"; } \
  && ok "haiku stale prompt.md is not used" || ng "haiku stale prompt.md was used"

# プロンプトの元ファイルが無ければ、claude を呼ばずに止める
clear_captures
(cd "$T/hcaller" && CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/missing.md" hout) >/dev/null 2>&1; code=$?
{ [ $code -ne 0 ] && [ ! -e "$HARGS_FILE" ]; } && ok "haiku missing prompt: aborted before claude" || ng "haiku missing prompt (exit=$code)"

# structured_output が無い応答は、終了コード 5 で止まる
clear_captures
(cd "$T/hcaller" && FAKE_MODE=noschema CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/hp.md" hout-noschema) >/dev/null 2>&1; code=$?
[ $code -eq 5 ] && ok "haiku missing structured_output: exit 5" || ng "haiku missing structured_output (exit=$code)"

# 角括弧を含む出力フォルダでも last.json が書ける
clear_captures
(cd "$T/hcaller" && CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/hp.md" "hb[test]") >/dev/null 2>&1; code=$?
{ [ $code -eq 0 ] && [ -s "$T/hcaller/hb[test]/last.json" ]; } \
  && ok "haiku bracket output folder: last.json written" || ng "haiku bracket output folder (exit=$code)"

# プロンプトが出力先の prompt.md 自身でも動く (写さずに使う)
mkdir -p "$T/hself" && echo "SELF-MARKER" > "$T/hself/prompt.md"
clear_captures
(cd "$T/hcaller" && CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/hself/prompt.md" "$T/hself") >/dev/null 2>&1; code=$?
{ [ $code -eq 0 ] && grep -q "SELF-MARKER" "$HPROMPT_FILE" && [ -s "$T/hself/last.json" ]; } \
  && ok "haiku prompt is its own prompt.md: runs without copying" || ng "haiku self prompt (exit=$code)"

# プロンプトが出力先の result.json のときは、入力を消さずに exit 2 で止める
mkdir -p "$T/hres" && echo "INPUT-KEEP" > "$T/hres/result.json"
clear_captures
(cd "$T/hcaller" && CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/hres/result.json" "$T/hres") >/dev/null 2>&1; code=$?
{ [ $code -eq 2 ] && [ "$(cat "$T/hres/result.json")" = "INPUT-KEEP" ] && [ ! -e "$HARGS_FILE" ]; } \
  && ok "haiku prompt is result.json: exit 2, input kept" || ng "haiku result.json input (exit=$code)"

# result.json が null (JSON として読めても、オブジェクトではない) なら exit 4、last.json は作らない
clear_captures
(cd "$T/hcaller" && FAKE_MODE=null CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/hp.md" hout-null) >/dev/null 2>&1; code=$?
{ [ $code -eq 4 ] && [ ! -e "$T/hcaller/hout-null/last.json" ]; } \
  && ok "haiku result null: exit 4, no last.json" || ng "haiku result null (exit=$code)"

# is_error:true なら exit 6、last.json は作らない
clear_captures
(cd "$T/hcaller" && FAKE_MODE=iserror CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/hp.md" hout-iserror) >/dev/null 2>&1; code=$?
{ [ $code -eq 6 ] && [ ! -e "$T/hcaller/hout-iserror/last.json" ]; } \
  && ok "haiku is_error: exit 6, no last.json" || ng "haiku is_error (exit=$code)"

# claude が 13 で失敗したら、終了コード 13 を保持し、last.json は作らない
clear_captures
(cd "$T/hcaller" && FAKE_MODE=exit13 CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/hp.md" hout-exit13) >/dev/null 2>&1; code=$?
[ $code -eq 13 ] && [ ! -e "$T/hcaller/hout-exit13/last.json" ] \
  && ok "haiku CLI exit 13: code kept, no last.json" || ng "haiku CLI exit 13 (exit=$code)"

# --- run-codex-review: 偽の codex。FAKE_CODEX_FAIL=n なら部分的な結果を書いて n で失敗、FAKE_CODEX_EMPTY=1 なら空の結果で 0 ---
CFAKE="$T/fake-codex.sh"
cat > "$CFAKE" <<'SH'
#!/usr/bin/env bash
# 受け取った引数を CARGS_FILE に、stdin を CPROMPT_FILE に残し、-o の先に書く
printf '%s\n' "$@" > "$CARGS_FILE"
cat > "$CPROMPT_FILE"
out=""
while [ $# -gt 0 ]; do
  case "$1" in -o) out="$2"; shift 2;; *) shift;; esac
done
if [ -n "${FAKE_CODEX_FAIL:-}" ]; then echo PARTIAL > "$out"; exit "$FAKE_CODEX_FAIL"; fi
if [ "${FAKE_CODEX_EMPTY:-0}" = 1 ]; then : > "$out"; exit 0; fi
echo "REVIEW-OK" > "$out"
SH
chmod +x "$CFAKE"
# 一時の git リポジトリ (BASE-MARK という名前のブランチを持つ) と、Git の外のフォルダ
CG="$T/cgit"; mkdir -p "$CG"
git init -q "$CG" && git -C "$CG" config user.email t@example.com && git -C "$CG" config user.name t
echo base > "$CG/f.txt" && git -C "$CG" add f.txt && git -C "$CG" commit -q -m base && git -C "$CG" branch BASE-MARK
mkdir -p "$T/cnogit" "$T/ccaller"
echo "FOCUS-MARK" > "$T/ccaller/focus.md"
clear_captures
(cd "$T/ccaller" && CODEX="$CFAKE" bash "$HERE/run-codex-review.sh" "$CG" "BASE-MARK" rout focus.md) >/dev/null 2>&1; code=$?
[ "$(grep -A1 -x -- '-m' "$CARGS_FILE" | tail -1)" = "gpt-6.2-sol" ] \
  && ok "codex review model default: gpt-6.2-sol" || ng "codex review model default"
[ "$(grep -A1 -x -- '-s' "$CARGS_FILE" | tail -1)" = "read-only" ] \
  && ok "codex review sandbox: read-only" || ng "codex review sandbox"
{ grep -q "BASE-MARK" "$CPROMPT_FILE" && grep -q "FOCUS-MARK" "$CPROMPT_FILE" && [ -s "$T/ccaller/rout/review.md" ] && [ $code -eq 0 ]; } \
  && ok "codex review: base-ref and focus reach the prompt, review.md written" || ng "codex review prompt/output (exit=$code)"

# 存在しない焦点ファイルは、codex を呼ばずに止める
clear_captures
(cd "$T/ccaller" && CODEX="$CFAKE" bash "$HERE/run-codex-review.sh" "$CG" "BASE-MARK" rmiss missing.md) >/dev/null 2>&1; code=$?
{ [ $code -ne 0 ] && [ ! -e "$CARGS_FILE" ]; } && ok "codex review missing focus: aborted before codex" || ng "codex review missing focus (exit=$code)"

# Git の外のフォルダや、存在しない base-ref は、codex を呼ばずに exit 2 で止める
clear_captures
(cd "$T/ccaller" && CODEX="$CFAKE" bash "$HERE/run-codex-review.sh" "$T/cnogit" "BASE-MARK" rnogit) >/dev/null 2>&1; code=$?
{ [ $code -eq 2 ] && [ ! -e "$CARGS_FILE" ]; } && ok "codex review outside git: exit 2, codex not called" || ng "codex review outside git (exit=$code)"
clear_captures
(cd "$T/ccaller" && CODEX="$CFAKE" bash "$HERE/run-codex-review.sh" "$CG" "no-such-ref" rbadref) >/dev/null 2>&1; code=$?
{ [ $code -eq 2 ] && [ ! -e "$CARGS_FILE" ]; } && ok "codex review missing base-ref: exit 2, codex not called" || ng "codex review missing base-ref (exit=$code)"

# 焦点ファイルが出力先の review.md と同じなら、入力を消さずに exit 2 で止める
mkdir -p "$T/ccaller/rsame" && echo "SAME-KEEP" > "$T/ccaller/rsame/review.md"
clear_captures
(cd "$T/ccaller" && CODEX="$CFAKE" bash "$HERE/run-codex-review.sh" "$CG" "BASE-MARK" rsame rsame/review.md) >/dev/null 2>&1; code=$?
{ [ $code -eq 2 ] && [ "$(cat "$T/ccaller/rsame/review.md")" = "SAME-KEEP" ] && [ ! -e "$CARGS_FILE" ]; } \
  && ok "codex review focus is review.md: exit 2, input kept" || ng "codex review focus same as review.md (exit=$code)"

# codex が 17 で失敗したら、終了コード 17 を保持し、部分的な review.md も残さない
clear_captures
(cd "$T/ccaller" && FAKE_CODEX_FAIL=17 CODEX="$CFAKE" bash "$HERE/run-codex-review.sh" "$CG" "BASE-MARK" r17) >/dev/null 2>&1; code=$?
[ $code -eq 17 ] && [ ! -e "$T/ccaller/r17/review.md" ] \
  && ok "codex CLI exit 17: code kept, partial review.md removed" || ng "codex CLI exit 17 (exit=$code)"

# codex が 0 で終わり、review.md が空なら exit 5
clear_captures
(cd "$T/ccaller" && FAKE_CODEX_EMPTY=1 CODEX="$CFAKE" bash "$HERE/run-codex-review.sh" "$CG" "BASE-MARK" rempty) >/dev/null 2>&1; code=$?
[ $code -eq 5 ] && ok "codex exit 0 with empty review.md: exit 5" || ng "codex empty review.md (exit=$code)"

# 角括弧を含む出力フォルダでも成功する
clear_captures
(cd "$T/ccaller" && CODEX="$CFAKE" bash "$HERE/run-codex-review.sh" "$CG" "BASE-MARK" "rb[test]") >/dev/null 2>&1; code=$?
{ [ $code -eq 0 ] && [ -s "$T/ccaller/rb[test]/review.md" ]; } \
  && ok "codex review bracket output folder: review.md written" || ng "codex review bracket output folder (exit=$code)"

# review.md が作られない失敗は、0 以外で止まる
clear_captures
(cd "$T/ccaller" && FAKE_CODEX_FAIL=1 CODEX="$CFAKE" bash "$HERE/run-codex-review.sh" "$CG" "BASE-MARK" rfail) >/dev/null 2>&1; code=$?
[ $code -ne 0 ] && ok "codex review without review.md: nonzero exit" || ng "codex review failure (exit=$code)"

# --- apply-commit-plan: files が空の項目は、dry-run も本番も exit 2 で何もコミットしない ---
R6="$T/emptyfiles"; mkrepo "$R6"
printf '%s' '{"shared_files":[],"items":[{"id":"A","message":"add x","files":["x.txt"]},{"id":"B","message":"empty","files":[]}]}' > "$T/empty-plan.json"
before="$(git -C "$R6" rev-parse HEAD)"
node "$HERE/apply-commit-plan.mjs" "$R6" "$T/empty-plan.json" --dry-run >/dev/null 2>&1; dcode=$?
node "$HERE/apply-commit-plan.mjs" "$R6" "$T/empty-plan.json" >/dev/null 2>&1; code=$?
{ [ $dcode -eq 2 ] && [ $code -eq 2 ] && [ "$(git -C "$R6" rev-parse HEAD)" = "$before" ] \
  && [ -z "$(git -C "$R6" diff --cached --name-only)" ]; } \
  && ok "empty files in a plan: exit 2 (dry-run and live), nothing committed" || ng "empty files (dry-run=$dcode, run=$code)"

# 角括弧を含むファイル名は、パススペックとして展開されず、そのファイルだけがコミットされる
R7="$T/bracket"; git init -q "$R7" && git -C "$R7" config user.email t@example.com && git -C "$R7" config user.name t
echo base > "$R7/base.txt" && git -C "$R7" add base.txt && git -C "$R7" commit -q -m base
echo a > "$R7/a[1].txt"
printf '%s' '{"shared_files":[],"items":[{"id":"A","message":"add a1","files":["a[1].txt"]}]}' > "$T/bracket-plan.json"
node "$HERE/apply-commit-plan.mjs" "$R7" "$T/bracket-plan.json" >/dev/null 2>&1; code=$?
{ [ $code -eq 0 ] && [ "$(git -C "$R7" show --name-only --format= HEAD)" = "a[1].txt" ] \
  && [ "$(git -C "$R7" rev-list --count HEAD)" = "2" ]; } \
  && ok "bracket file name: exactly that one file committed" || ng "bracket file name (exit=$code)"

# --- run-haiku-exec: 欠落した応答は、last.json を作らずに止める ---
clear_captures
(cd "$T/hcaller" && FAKE_MODE=badplan CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/hp.md" hout-badplan) >/dev/null 2>&1; code=$?
{ [ $code -eq 5 ] && [ ! -e "$T/hcaller/hout-badplan/last.json" ]; } \
  && ok "haiku items [null]: exit 5, no last.json" || ng "haiku items [null] (exit=$code)"

# subtype が無い応答は、成功と見なさず exit 6 で止める
clear_captures
(cd "$T/hcaller" && FAKE_MODE=nosubtype CLAUDE="$HFAKE" bash "$HERE/run-haiku-exec.sh" "$T/hwork" "$T/hp.md" hout-nosubtype) >/dev/null 2>&1; code=$?
{ [ $code -eq 6 ] && [ ! -e "$T/hcaller/hout-nosubtype/last.json" ]; } \
  && ok "haiku missing subtype: exit 6, no last.json" || ng "haiku missing subtype (exit=$code)"

# --- run-codex-review: 角括弧を含む作業フォルダ、.git ディレクトリ自体 ---
# Git for Windows は、MSYS 形式の角括弧つきパスを -C に渡すと pathspec を解決できないので、Windows 形式で渡す
WT="$T/[wt]"; mkdir -p "$WT"; WT_WIN="$(cygpath -w "$WT")"
git init -q "$WT_WIN" && git -C "$WT_WIN" config user.email t@example.com && git -C "$WT_WIN" config user.name t
echo base > "$WT/f.txt" && git -C "$WT_WIN" add f.txt && git -C "$WT_WIN" commit -q -m base && git -C "$WT_WIN" branch BASE-MARK
clear_captures
(cd "$T/ccaller" && CODEX="$CFAKE" bash "$HERE/run-codex-review.sh" "$WT" "BASE-MARK" rwt) >/dev/null 2>&1; code=$?
# 角括弧つきの作業フォルダでも、事前検査と codex の呼び出しが通ること (CARGS に -C の Windows パスが入る)
{ [ $code -eq 0 ] && [ -s "$T/ccaller/rwt/review.md" ]; } \
  && ok "codex review bracket worktree: review.md written" || ng "codex review bracket worktree (exit=$code)"

clear_captures
(cd "$T/ccaller" && CODEX="$CFAKE" bash "$HERE/run-codex-review.sh" "$CG/.git" "BASE-MARK" rgitdir) >/dev/null 2>&1; code=$?
{ [ $code -eq 2 ] && [ ! -e "$CARGS_FILE" ]; } \
  && ok ".git directory as worktree: exit 2, codex not called" || ng ".git directory (exit=$code)"

# --- run-codex-exec: P が出力先の last.json (events.jsonl, stderr.log) と同じなら、入力を消さずに exit 2 ---
for o in last.json events.jsonl stderr.log; do
  mkdir -p "$T/xo-$o" && echo "INPUT-KEEP" > "$T/xo-$o/$o"
  clear_captures
  (CODEX="$CFAKE" bash "$HERE/run-codex-exec.sh" "$CG" "$T/xo-$o/$o" "$T/xo-$o") >/dev/null 2>&1; code=$?
  { [ $code -eq 2 ] && [ "$(cat "$T/xo-$o/$o")" = "INPUT-KEEP" ] && [ ! -e "$CARGS_FILE" ]; } \
    && ok "codex exec prompt is $o: exit 2, input kept, codex not called" || ng "codex exec prompt is $o (exit=$code)"
done

exit $fail
