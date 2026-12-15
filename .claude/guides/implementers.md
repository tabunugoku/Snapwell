# 体制と分担（Neon 統括・異プロバイダ分離ハイブリッド体制）

CLAUDE.md の「体制と分担」から詳細を移した。実装役の割り当て、`/codex-prompt`、PR を作るときに読む。

## 不変ルール

- 実装と敵対的レビューは必ず**別プロバイダ**（Google ⇔ OpenAI。2027/1/1 までは Anthropic も含む）の独立ワーカーで分離する。
- 実装役は CLAUDE.md の「守ること」と「コードとコメントの書き方」を読む（Claude Code は作業フォルダの CLAUDE.md を読む。`run-codex-exec.sh` と `run-codex-review.sh` は `project_doc_fallback_filenames` で CLAUDE.md を読ませる）。

## 統括（固定）

- **Neon**（`antigravity` / `gemini-4-neon`、`high`）: 設計、モックアップ判断、スキル選択、指示プロンプトの作成、ビルド・テスト・format・実機確認の統括、コミット、PR、リリース。

## Phase 1（2027/1/1 まで: 3 プロバイダ移行・Claude Pro 残枠活用期）

- **通常実装**: `claude` / `claude-sonnet-5-5`（軽微は `claude-haiku-5-5`、難所は `claude-opus-5-5`）。
- **高難度実装・移行リハーサル**: `codex` / `gpt-6.2-sol`（`medium`）〜 `gpt-6.3-astra`（`medium`）。
- **敵対的レビュー（`constraints-reviewer` の観点を含む）**:
  - Claude 実装時 → `codex` / `gpt-6.2-sol`（`high`）または `gpt-6.3-astra`（`high`）。
  - Codex 実装時 → `antigravity` / `gemini-4-neon`（独立ワーカー）または `claude` / `claude-fable-5-2`。

## Phase 2（2027/1/2 以後: 恒久体制 — Google Antigravity ＋ OpenAI Codex ハイブリッド 2 レーン制）

2027/1/2 の Claude Pro 解約により、`claude` CLI（`--agent claude`）の呼び出しを終了する。

- **標準レーン（クォータ温存型）**: 文言・i18n・テスト追加・Dependabot・中規模の UI/Core 修正。
  - 実装: `antigravity` / `gemini-4-hydrogen`（または `gemini-4-carbon`）。
  - 敵対的レビュー: `codex` / `gpt-6.2-sol`（`high`）。
- **高難度レーン（実装力優先型）**: Win32 API・DPI・マルチモニター復元・NativeAOT・難解なバグ。
  - 実装: `codex` / `gpt-6.2-sol`（`medium`）〜 `gpt-6.3-astra`（`medium`〜`high`）。超軽微は `gpt-6-luna`。
  - 敵対的レビュー: `antigravity` / `gemini-4-neon`（`high`〜`xhigh` の独立ワーカー）。
- **リリース前・重要設計の追加検算**: `codex` / `gpt-6.3-astra`（`high`）。視覚・UI の目視補助に `gpt-6.1-terra`。第 3 の視点が必要な重要判断に限り、Antigravity 枠経由の `claude-opus-5-5` を予備カードとして使ってよい（常用しない）。

## 呼び出し方法（2 通り）

- **Orca オーケストレーション（既定・主経路）**: `orca orchestration worker-start --environment local --agent <agent> --model <model> --spec-file <prompt.md> --worktree path:<作業フォルダ>`。完了通知（`worker_done`）を待ち、ポーリングしない。
- **ヘッドレス CLI（`.claude/codex/`、予備）**: コミット計画 JSON による自動分割コミットなどが要るときに使う。
  - 敵対的レビュー: `.claude/codex/run-codex-review.sh <worktree> <base-ref> <出力フォルダ> [focus.md] [effort]`（read-only。Codex 以外が実装した差分に対する予備のレビュー用。Codex 実装の差分には使わない）
  - コミット: `node .claude/codex/apply-commit-plan.mjs <worktree> <出力フォルダ>/last.json`（既定の Co-Authored-By は統括 Neon の行。`CO_AUTHOR` で変えられ、`none` でなし）
  - `run-codex-exec.sh`・`run-agy-exec.sh` も予備として残す。
  - **`run-haiku-exec.sh` の整理方針**: 2027/1/1 までの移行期だけ残し、2027/1/2 の Claude Pro 解約後に削除する（`check-scripts.sh` の該当テストもあわせて削除）。

## 料金・認証

サブスクリプションの枠だけを使う。API キー課金は使わない（`ANTHROPIC_API_KEY`・`OPENAI_API_KEY`・`GEMINI_API_KEY` は使わない）。2027/1/2 以後は Google（`agy`）と ChatGPT（`codex login`）の 2 契約で運用する。

## 制限・障害時の扱い

- 片方のプロバイダが利用制限に達したときは、標準レーンと高難度レーンを入れ替えて、異プロバイダの分離を保ったまま続けてよい。
- 両方とも使えないとき、または Neon が代わりに実装するときは、ユーザーに確認し、PR の説明に明記する。止まった作業、制限が解ける時刻（出力にあれば）、残りの項目を示して確認する。
- **Neon が実装した作業の独立確認**: 実装も確認も Neon が行うと、同じ目で見てしまう。必ず別プロバイダ（Codex）の独立レビューを受ける。制限などで別プロバイダのレビューがすぐ実行できないときは、ユーザーへ状況と解除予定時刻（出力にあれば）を共有し、独立レビューが終わるまでマージを保留する。

## 標準フロー

1. 要件の確認・設計・使用するスキルの選定（Neon）。`docs/DESIGN.md`、必要ならモックアップを読む。
2. 作業フォルダの準備。`git worktree add ../Snapwell-wt/<名前> -b <系統>/<名前> origin/main` で作る。復元は、ワーカーを起動する前に完了させる。Orca の既定は `scripts.setup`（`orca.yaml`）の完了を待たずにエージェントを起動するので、Orca 側で setup 完了待ちの設定を有効にするか、起動前に `dotnet restore Snapwell.sln` の完了を確かめる。`orca.yaml` が無い旧ブランチや、手動で作った worktree では、手動で `dotnet restore Snapwell.sln` を実行する。`-r` は付けない。`Directory.Build.props` の `RuntimeIdentifiers` で x64 と ARM64 の両方を復元する。実装役は `dotnet restore` を実行しない。
3. 実装指示プロンプトの作成（`.claude/skills/codex-prompt/SKILL.md` に従う）。項目ごとに触ってよいファイルを決め、項目の間でファイルを重ねない。各項目に受け入れ条件（テストで確かめる形）と競合・境界の観点を書き、最後の応答をコミット計画の JSON にさせる。
4. 実装依頼。上の「呼び出し方法」で、レーンに合ったエージェントとモデルを選んで起動し、完了通知（`worker_done`）を待つ。
5. Neon が差分を確認し、`powershell -ExecutionPolicy Bypass -File tools/verify.ps1` を通す（App と Settings の両 RID の Release ビルド、`dotnet test`、`dotnet format --verify-no-changes`）。WinUI の XAML を変えたときは、PR の前に実際に起動して画面が開くことを確かめる。
6. Neon が 1 項目 1 コミットでコミットする（`apply-commit-plan.mjs` を使うときは先に `--dry-run` で確かめる）。push して PR を作る。
7. 実装と別プロバイダの独立レビューワーカーに、敵対的レビューとあわせて `.claude/agents/constraints-reviewer.md` の観点 1〜9 を点検させる（Claude のサブエージェントには頼らない）。フォーカスの文に「指摘ごとに、マージを止めるもの（ブロッカー）か後回しでよいものかを書く」を入れる。実装した本人のモデルによるレビューは行わない。
8. ブロッカーの指摘だけを直す（やり取りは 2 往復まで。原則として実装したワーカーに戻す）。後回しの指摘は `docs/MANUAL_TEST.md` か、次の作業の候補に回す。採否の最後の判断は Neon が行う。
9. main へのマージ（ユーザーが指示したときだけ）→ worktree とブランチを消す。

## 守ること（作業の進め方）

- **コミットと push は Neon が行う**。実装役にはコミットと push を禁じる。
- **禁止の担保**: Orca ワーカー（`worker-start`）には `--disallowedTools` を渡せないので、プロンプトで「コミット・push・git 全般・gh・PowerShell を使わない」と明記する。ヘッドレスの `run-haiku-exec.sh` は `--disallowedTools` で `Bash(git *)`・`Bash(gh *)`・`Bash(node .claude/codex/apply-commit-plan*)`・`PowerShell` を禁じるが、`claude -p` はユーザー設定（`~/.claude/settings.json` など）も読み込むため、そこに足された許可で上書きされうる。
- **OS の守りは無い**: Windows ネイティブの Claude Code には OS レベルのサンドボックスが無い。そのため、どちらの経路でも担保は「プロンプトでの明示禁止」「リポジトリの `.claude/settings.json` の最小許可（`dotnet build`・`dotnet test`・`dotnet format` だけ）」「実行後の Neon の確認」の 3 つで行う。実行後は Neon が `git status --short`・`git diff --stat`・`git log --oneline -3` を見て、コミット・ブランチの変更・意図しない編集が無いことを確かめる。
- **並行作業は触るファイルが重ならないものだけ**。作業ごとに別の worktree とブランチにする。完了の通知を受けてから次へ進む。
- **後片付け**: 起動のスクリプトは、終わったあとに worktree を参照するプロセスの数（`leftover=`）を出す。0 でなければ、その worktree を参照するプロセスだけを止める（dotnet のビルドサーバー `VBCSCompiler` や `MSBuild` が残りやすい）。
- **Windows の注意**: シェルの Git Bash は `C:\Program Files\Git\bin\bash.exe` を使う。Git Bash から `cmd.exe /d /c` などを渡すと、MSYS が `/d` をパスに変えるので、PowerShell から呼ぶ。
- **テストと format の扱い**: 実装役がサンドボックスの中で `dotnet test` や `dotnet format` を実行して止まったときは、checks を `not_run` にして notes に書く。テストと format は Neon がローカルで実行する。
- **変更の上限**: 1 つのプロンプトの項目は、多くても 5〜6 個にする。
