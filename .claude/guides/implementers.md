# 体制と分担（Neon・Claude Haiku・GPT6.2 Sol）

CLAUDE.md の「体制と分担」から詳細を移した。実装役の割り当て、`/codex-prompt`、PR を作るときに読む。
旧体制（Opus 5.5 統括・Codex 実装・Gemini 補助）から移行した。旧体制のスクリプトは予備として残す。

実装役は CLAUDE.md の「守ること」と「コードとコメントの書き方」を読む（Claude Haiku は作業フォルダの CLAUDE.md を Claude Code が読む。`run-codex-exec.sh` と `run-codex-review.sh` は `project_doc_fallback_filenames` で CLAUDE.md を読ませる）。

## 役割分担

- **Neon（Gemini 4 Neon）**: 統括。設計、モックアップ判断、適切なスキルの選択、他エージェントへの指示（プロンプト）の作成、ビルド・テスト・format・実機確認の統括、コミット、PR、リリース。
- **Claude Haiku（`claude-haiku-5-5`）**: 実装役。Neon から渡されたプロンプトの範囲で実装・単体テスト作成・ビルド確認を行う。コミット・push はしない。
- **GPT6.2 Sol（`gpt-6.2-sol`）**: 敵対的レビュー役。実装とは別系統のモデルとして差分を敵対的に点検する。指摘ごとに「マージを止めるもの（ブロッカー）」と「後回しでよいもの」を分ける。あわせて `constraints-reviewer` の観点で CLAUDE.md の「守ること」を点検する（`constraints-reviewer` 自体は Claude のサブエージェント）。
- **ChatGPT 契約終了後の移行（2026 年 12 月中旬〜）**: ChatGPT の契約が無効になり次第、`codex` の呼び出しをやめる。敵対的レビューは **Neon が引き継ぐ**。実装役 Claude Haiku とは別モデルとしての独立性を保つため、Neon が実装の差分を読むときは、実装の経緯を前提にせず、CLAUDE.md の「守ること」と受け入れ条件から点検する。

## 呼び出し方法（2 通り）

- **Orca オーケストレーション（既定）**: `orca orchestration worker-start --environment local` で起動する。実装役は `--agent claude --model claude-haiku-5-5`、敵対的レビュー役は `--agent codex --model gpt-6.2-sol`。完了通知（`worker_done`）を待ち、ポーリングしない。
- **ヘッドレス CLI（`.claude/codex/`）**: コミット計画 JSON による自動分割コミットなどを使いたいときに使う。
  - 実装: `.claude/codex/run-haiku-exec.sh <worktree> <prompt.md> <出力フォルダ> [model]`（既定の model は `claude-haiku-5-5`）
  - 敵対的レビュー: `.claude/codex/run-codex-review.sh <worktree> <base-ref> <出力フォルダ> [focus.md] [effort]`（read-only）
  - コミット: `node .claude/codex/apply-commit-plan.mjs <worktree> <出力フォルダ>/last.json`（既定の Co-Authored-By は統括 Neon の行。`CO_AUTHOR` で変えられ、`none` でなし）
  - `run-codex-exec.sh`・`run-agy-exec.sh` は旧体制互換・予備として残す。

## 料金・認証

Claude・ChatGPT・Google のサブスクリプションの枠で動かす。API キー課金は使わない（`ANTHROPIC_API_KEY`・`OPENAI_API_KEY`・`GEMINI_API_KEY` は使わない）。Claude Code のログイン、`codex login`（ChatGPT のログイン）、agy の Google アカウントのログインを使う。

## 制限・障害時の扱い

- **Claude Haiku が利用制限などで動かないとき**: 自動で別のモデルに切り替えない。ユーザーに、制限のリセットを待つか、Neon で代替実装するかを確認する。Neon で実装したときは、PR の説明に「実装役の制限のため Neon が実装」と明記する。
- **GPT6.2 Sol が契約終了前に制限で使えないとき**: 制限の解除を待つか、Neon によるレビューに切り替えるかを Neon が判断する。制限の解除時刻が出力にあれば、それも見る。契約終了後は、自動で Neon が敵対的レビューを行う。
- 両方とも使えないときは、ユーザーに、開発を止めて制限のリセットを待つか、Neon で続けるかを確認する。確認するときは、止まった作業、制限が解ける時刻（出力にあれば）、残りの項目を示す。
- **Neon が実装した作業の独立確認**: 実装も確認も Neon が行うと、同じ目で見てしまう。そのため、ユーザーの確認を受けるか、テストと `constraints-reviewer` の点検（CLAUDE.md の「守ること」）を徹底し、PR の説明にどちらで確認したかを書く。

## 標準フロー

1. 要件の確認・設計・使用するスキルの選定（Neon）。`docs/DESIGN.md`、必要ならモックアップを読む。
2. ブランチ／worktree の準備と `dotnet restore`。`git worktree add ../Snapwell-wt/<名前> -b claude-haiku/<名前> origin/main` で作業フォルダを作り、そこで `dotnet restore` をしておく（`-r` は付けない。`Directory.Build.props` の `RuntimeIdentifiers` で x64 と ARM64 の両方を復元する）。実装役は `dotnet restore` を実行しない。
3. 実装指示プロンプトの作成（`.claude/skills/codex-prompt/SKILL.md` に従う）。項目ごとに触ってよいファイルを決め、項目の間でファイルを重ねない。各項目に受け入れ条件（テストで確かめる形）と競合・境界の観点を書き、最後の応答をコミット計画の JSON にさせる。
4. 実装依頼。Orca ワーカーなら `orca orchestration worker-start --environment local --agent claude --model claude-haiku-5-5 --spec-file <prompt.md> --worktree path:<作業フォルダ>` で起動し、完了通知（`worker_done`）を待つ。ヘッドレスなら `.claude/codex/run-haiku-exec.sh <worktree> <prompt.md> <出力フォルダ>` を Bash の `run_in_background` で起動する（統括 Neon が使う）。
5. Neon が差分を確認し、ローカルで `src/Snapwell.App` と `src/Snapwell.Settings` を、変更箇所にかかわらず必ず `win-x64`・`win-arm64` の両方でビルドし（`--no-restore`）、`dotnet test --no-restore`、`dotnet format --verify-no-changes --no-restore` を通す。WinUI の XAML を変えたときは、PR の前に実際に起動して画面が開くことを確かめる。
6. 1 項目 1 コミットでコミットする（`apply-commit-plan.mjs` で項目ごとに当てる。先に `--dry-run` で確かめる。手で分けるときも項目ごとに）。push して PR を作る。
7. GPT6.2 Sol による敵対的レビュー（Orca の `--agent codex --model gpt-6.2-sol`、またはヘッドレスの `run-codex-review.sh`）と、`constraints-reviewer` による点検。フォーカスの文に「指摘ごとに、マージを止めるものか後回しでよいものかを書く」を入れる。実装役と別のモデルに見せるため、実装した本人（Claude Haiku）のレビューは行わない。ChatGPT の契約終了後（2026 年 12 月中旬〜）は、Orca の codex と `run-codex-review.sh` を呼ばず、Neon が差分を読んで同じ観点で点検する。
8. マージを止める指摘だけを直す（やり取りは 2 往復まで。原則としてその作業を実装した Claude Haiku に戻す）。後回しの指摘は `docs/MANUAL_TEST.md` か、次の作業の候補に回す。採否の最後の判断は Neon が行う。
9. main へのマージ（ユーザーが指示したときだけ）→ worktree とブランチを消す。

## 守ること（作業の進め方）

- **コミットと push は Neon が行う**。実装役にはコミットと push を禁じる。
- **禁止の担保（経路ごとの違い）**: Orca ワーカー（`worker-start`）には `--disallowedTools` を渡せないので、プロンプトで「コミット・push・git 全般・gh・PowerShell を使わない」と明記する。ヘッドレスの `run-haiku-exec.sh` は `--disallowedTools` で `Bash(git *)`・`Bash(gh *)`・`Bash(node .claude/codex/apply-commit-plan*)`・`PowerShell` を禁じるが、`claude -p` はユーザー設定（`~/.claude/settings.json` など）も読み込むため、そこに足された許可で上書きされうる。
- **OS の守りは無い**: Windows ネイティブの Claude Code には OS レベルのサンドボックスが無い。そのため、どちらの経路でも担保は「プロンプトでの明示禁止」「リポジトリの `.claude/settings.json` の最小許可（`dotnet build`・`dotnet test`・`dotnet format` だけ）」「実行後の Neon の確認」の 3 つで行う。実行後は Neon が `git status --short`・`git diff --stat`・`git log --oneline -3` を見て、コミット・ブランチの変更・意図しない編集が無いことを確かめる。
- **並行作業は触るファイルが重ならないものだけ**。作業ごとに別の worktree とブランチにする。完了の通知を受けてから次へ進む。
- **後片付け**: 起動のスクリプトは、終わったあとに worktree を参照するプロセスの数（`leftover=`）を出す。0 でなければ、その worktree を参照するプロセスだけを止める（dotnet のビルドサーバー `VBCSCompiler` や `MSBuild` が残りやすい）。
- **Windows の注意**: シェルの Git Bash は `C:\Program Files\Git\bin\bash.exe` を使う。Git Bash から `cmd.exe /d /c` などを渡すと、MSYS が `/d` をパスに変えるので、PowerShell から呼ぶ。
- **テストと format の扱い**: 実装役がサンドボックスの中で `dotnet test` や `dotnet format` を実行して止まったときは、checks を `not_run` にして notes に書く。テストと format は Neon がローカルで実行する。
- **変更の上限**: 1 つのプロンプトの項目は、多くても 5〜6 個にする。
