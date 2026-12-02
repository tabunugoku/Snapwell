// 使い方: node .claude/codex/apply-commit-plan.mjs <worktree> <last.json> [--dry-run]
// 実装役が返したコミット計画のとおり、項目ごとに git add と git commit をする。
// 複数の項目が触るファイル (shared_files) があれば、何もせずに止める (手で git add -p で分ける)。
// 終了コード: 2 引数・計画の形の不備・shared_files あり / 3 計画に無い変更 / 4 ステージ済みの変更 / 5 項目の外のファイルが入った（そのときは unstage する） / 6 複数の項目に属するファイル / 7 計画にあるが変更が無いファイル (何もコミットしない)。
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';

const usage = '使い方: node .claude/codex/apply-commit-plan.mjs <worktree> <last.json> [--dry-run]';
const [worktree, planPath, ...rest] = process.argv.slice(2);
if (!worktree || !planPath) {
  console.error(usage);
  process.exit(2);
}
// 不明な引数は実コミットせずに止める (--dryrun の誤記などで本番が走らないように)
if (rest.length > 1 || (rest.length === 1 && rest[0] !== '--dry-run')) {
  console.error(`不明な引数: ${rest.join(' ')}\n${usage}`);
  process.exit(2);
}
const dryRun = rest.length === 1;
const plan = JSON.parse(readFileSync(planPath, 'utf8'));
// --literal-pathspecs: 角括弧などを含むパスを、パススペックの glob として展開させない
const git = (...args) => execFileSync('git', ['--literal-pathspecs', '-C', worktree, ...args], { encoding: 'utf8' });
// -z の出力は NUL 区切り。パスをクォートせずに、空白や非 ASCII のままで比較する
const nul = (out) => out.split('\0').filter(Boolean);
// git status --porcelain -z: 「XY パス」の後に、rename/copy では元のパスが別のトークンで続く。元のパスは数えない
function changedPaths(out) {
  const tokens = nul(out);
  const paths = [];
  for (let i = 0; i < tokens.length; i++) {
    const entry = tokens[i];
    const [x, y] = entry;
    paths.push(entry.slice(3));
    if (x === 'R' || x === 'C' || y === 'R' || y === 'C') i++;
  }
  return paths;
}
// コミット: 件名の末尾に、統括の Co-Authored-By を付ける。CO_AUTHOR で変えられ、none なら付けない
const coAuthor = process.env.CO_AUTHOR;
const trailer = coAuthor === 'none' ? ''
  : coAuthor ? `\n\nCo-Authored-By: ${coAuthor}\n`
  : '\n\nCo-Authored-By: Gemini 4 Neon <noreply@google.com>\n';

// 計画の形を確かめる。不備があれば、何もコミットせずに止める (--dry-run も含む)
const nonEmptyString = (s) => typeof s === 'string' && s !== '';
const validShape = Array.isArray(plan.items) && Array.isArray(plan.shared_files)
  && plan.items.every((item) => item && typeof item.message === 'string' && item.message.trim() !== ''
    && Array.isArray(item.files) && item.files.length > 0 && item.files.every(nonEmptyString));
if (!validShape) {
  console.error('計画の items・files・message の形が不正。何もコミットしない');
  process.exit(2);
}
if (plan.shared_files.length) {
  console.error('shared_files があるので止める:', plan.shared_files.map((f) => f.path).join(', '));
  process.exit(2);
}
// shared_files は計画の自己申告なので、items の files そのものから複数の項目に属するパスを数える
const owners = new Map();
for (const item of plan.items) {
  for (const path of item.files) owners.set(path, [...(owners.get(path) ?? []), item.id]);
}
const duplicated = [...owners].filter(([, ids]) => ids.length > 1);
if (duplicated.length) {
  console.error('複数の項目に属するファイルがあるので止める:',
    duplicated.map(([path, ids]) => `${path} (${ids.join(', ')})`).join(', '));
  process.exit(6);
}
// すでにステージされた変更があると、git commit が項目の範囲を越えてまとめてコミットする
const staged = nul(git('diff', '--cached', '--name-only', '-z'));
if (staged.length) {
  console.error('ステージ済みの変更があるので止める (git restore --staged で戻す):', staged.join(', '));
  process.exit(4);
}
const changed = new Set(changedPaths(git('status', '--porcelain', '-uall', '-z')));
const planned = plan.items.flatMap((item) => item.files);
const plannedSet = new Set(planned);
// 双方向の照合: 実変更にあって計画に無いもの (3)、計画にあって実変更に無いもの (7)
const missing = [...changed].filter((path) => !plannedSet.has(path));
if (missing.length) {
  console.error('計画に無い変更があるので止める:', missing.join(', '));
  process.exit(3);
}
const unchanged = [...plannedSet].filter((path) => !changed.has(path));
if (unchanged.length) {
  console.error('計画にあるが変更が無いので止める (1 件もコミットしない):', unchanged.join(', '));
  process.exit(7);
}
for (const item of plan.items) {
  console.log(`${item.id}: ${item.message} (${item.files.length} files)`);
  if (dryRun) continue;
  git('add', '--', ...item.files);
  // コミットの前に、ステージされた内容が項目の範囲に収まるかを確かめる。外が入っていれば戻して止める
  const stagedAfter = nul(git('diff', '--cached', '--name-only', '-z'));
  const extra = stagedAfter.filter((path) => !item.files.includes(path));
  if (extra.length) {
    git('reset', '-q');
    console.error(`${item.id}: 項目の外のファイルがステージされた。コミットせずに止める:`, extra.join(', '));
    process.exit(5);
  }
  git('commit', '-q', '-m', item.message + trailer);
  const committed = nul(git('diff-tree', '--no-commit-id', '--name-only', '-r', '-z', 'HEAD'));
  const stray = committed.filter((path) => !item.files.includes(path));
  if (stray.length) {
    console.error(`${item.id}: 項目の外のファイルが入った。止める:`, stray.join(', '));
    process.exit(5);
  }
}
