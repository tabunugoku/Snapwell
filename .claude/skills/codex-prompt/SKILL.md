---
name: codex-prompt
description: Neon が作成し、実装役（Phase 1 は claude-sonnet-5-5 / codex、Phase 2 は標準レーンの antigravity と高難度レーンの codex）に渡す Snapwell の実装プロンプトを作る。引数は作業の内容（実装する機能、不具合の症状など）。
disable-model-invocation: true
argument-hint: <作業の内容>
---

# 実装役に渡すプロンプトを作る

作業の内容: `$ARGUMENTS`

## 手順

1. `docs/DESIGN.md` の該当の節と、関係するコードを読み、作る場所・直す場所を特定する（プロジェクト、ファイル、型、メソッドまで）。分からないところは「推測」と書く。実機で確かめた事実と推測を分ける。
2. 実装役を `.claude/guides/implementers.md` のレーンから選ぶ。Phase 1（2027/1/1 まで）は `claude` / `claude-sonnet-5-5` か `codex` / `gpt-6.2-sol`。Phase 2（2027/1/2 以後）は、標準レーンが `antigravity` / `gemini-4-hydrogen` など、高難度レーンが `codex` / `gpt-6.2-sol`・`gpt-6.3-astra`。作業の置き場所を決める:
   - 独立した作業なら、origin/main から `<系統>/<短い名前>`（例: `codex/xxx`、`gemini/xxx`、`claude/xxx`）の worktree を作る（`git worktree add ../Snapwell-wt/<短い名前> -b <系統>/<短い名前> origin/main`）。Orca なら `orca.yaml` の setup（`dotnet restore Snapwell.sln`）の完了を確かめてからワーカーを起動する。`orca.yaml` が無い旧ブランチや手動の worktree では、手動で実行しておく（`-r` は付けない。サンドボックスの中では NuGet に届かないため）。
   - まだ main にマージしていない作業の続きなら、そのブランチの worktree を使う。
3. 項目ごとに、触ってよいファイルを決める。項目の間で同じファイルを触らないように分ける（コミット計画を自動で当てるため）。`.csproj` やソリューションのように複数の項目が触りがちなファイルは、最初の項目にまとめる。
4. 下のひな形でプロンプトを書き、スクラッチパッドに `prompt-<短い名前>.md` として保存する。地の文は日本語。項目は A, B, C... と英字で番号を振る（1 項目 1 コミット）。文書の項目は `DOC` とする。
5. 受け入れ条件は、テストで確かめられる形で書く（「〜のとき、〜が 1 回だけ」「区画の合計幅が作業領域と一致する」など）。Win32 に依存する部分は、Core 側にインターフェースを挟んでテストできる形にさせる。競合・境界の観点には、DPI の違うモニター、負の座標のモニター、最小サイズより小さい区画、移動中のつかみ直し、フックのコールバックの遅延など、レビューで指摘されそうな場面を先に書く。
6. プロンプトを見せずに実装役に渡してよい（人の手を介さない運用）。次のどちらかで渡す:
   - Orca オーケストレーション（既定）: `orca orchestration worker-start --environment local --agent <agent> --model <model> --spec-file <prompt.md> --worktree path:<作業フォルダ>` で起動する。完了通知を待つ（ポーリングしない）。
   - ヘッドレス（予備）: `.claude/codex/run-codex-exec.sh` または `run-agy-exec.sh` を Bash の `run_in_background` で起動する（`run-haiku-exec.sh` は 2027/1/2 に廃止予定）。
   その後の流れは `.claude/guides/implementers.md` の「標準フロー」に従う。

## ひな形

```
<作業の 1 行の説明>。CLAUDE.md の「守ること」に従うこと。

【共通】
- いまの作業フォルダは worktree で、origin/main (<コミット>) から作ったブランチ <系統>/xxx（例: codex/xxx、gemini/xxx、claude/xxx）にいる。ブランチは作り直さない。
- コミットと push はしない (実装役はコミットを許されていない)。Neon が、最後の応答のコミット計画のとおりにコミットする。
- パッケージの復元は済んでいる。ネットワークは使えないので、ビルドとテストは --no-restore を付けて実行する。新しい NuGet パッケージは足さない (必要なら notes に書く)。
- 各項目のあとで次を実行し、通ること:
  - dotnet build src/Snapwell.App/Snapwell.App.csproj -c Release -r win-x64 --no-restore
  - dotnet build src/Snapwell.App/Snapwell.App.csproj -c Release -r win-arm64 --no-restore
  - dotnet build src/Snapwell.Settings/Snapwell.Settings.csproj -c Release -r win-x64 --no-restore
  - dotnet build src/Snapwell.Settings/Snapwell.Settings.csproj -c Release -r win-arm64 --no-restore
  - dotnet test --no-restore
  - dotnet format --verify-no-changes --no-restore
  - テストと format が止まったり失敗したりしたら、その結果を checks に書き、notes に理由を書く。止まったものは not_run にしてよい（Neon がローカルで再確認する）。
- main へのマージ、タグ、リリース、バージョン変更はしない。x86 や AnyCPU のビルド対象を足さない。DLL インジェクション・非公開 API を使わない。
- 触ってよいファイル:
  - A: <ファイル> と、そのテスト
  - B: <ファイル> と、そのテスト
  - 文書: docs/MANUAL_TEST.md (<節> を足す。すべて実機未確認)
  - ほかのファイルは触らない。
- 項目の間で同じファイルを触らない。
- 各項目に、修正前のコード (<コミット>) で失敗するテストを足す (新しい機能なら、その機能の振る舞いを確かめるテスト)。テストのクラス名とメソッド名は、確かめることが分かる英語の名前にする。

【A. <項目名> (<実機で確認済み / コードで確認済み / 推測>)】
目的・現象: <作るもの、またはユーザーが見たこと>
設計: <docs/DESIGN.md の節。式や数値はここに書き写す>
作り方・直し方: <番号付きで、具体的に。変えないこと・守ることも書く>
受け入れ条件 (それぞれテストで確かめる):
- <条件>
競合・境界の観点 (実装の前に確かめること):
- <場面>

【B. ...】

【最後に】
- 自分の差分を、上の受け入れ条件と競合・境界の観点で点検し、満たさない点があれば notes に書く。
- 最後の応答は、指定された JSON の形で返す:
  - items: 項目ごとに id ("A"・"B"・"DOC")、コミットのメッセージ (日本語。「Core: …」「Platform: …」「App: …」「Settings: …」「文書: …」の形)、その項目で変えたファイルの一覧 (新しいファイルとテストを含む)、修正前のコードでテストが失敗したか。
  - shared_files: 2 つ以上の項目が触ったファイル (無ければ空の配列)。
  - checks: build_x64・build_arm64・test・format の結果と、テストの件数の要約。
  - notes: 判断した点、点検で見つけた点。
  - manual_test: 実機で確かめてほしい点。
```

## 守ること

- 決まっている方針（CLAUDE.md の「守ること」）を変える指示を入れない。
- 1 つのプロンプトの項目は多くても 5〜6 個にする。それより多ければ分ける。
- 実在の個人のアカウント名やファイル名をプロンプトに書かない。
