// 映像と ElevenLabs 効果音・BGM を同期ミックスして音付き MP4 を書き出す。
import { readFileSync, existsSync, mkdirSync } from 'node:fs';
import { resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawnSync } from 'node:child_process';

const here = dirname(fileURLToPath(import.meta.url));
const arg = (name, def) => { const i = process.argv.indexOf(`--${name}`); return i > 0 ? process.argv[i + 1] : def; };
const lang = arg('lang', 'ja');

const outDir = resolve(here, 'out');
const langDir = resolve(outDir, lang);
const silentMp4 = resolve(langDir, `snapwell-wheel-${lang}-silent.mp4`);
const cuesFile = resolve(langDir, 'cues.json');
const sfxDir = resolve(here, 'audio', 'sfx');
const bgmFile = resolve(here, '..', 'audio', 'bgm', 'bgm.mp3');
const finalMp4 = resolve(outDir, `snapwell-wheel-${lang}.mp4`);

if (!existsSync(silentMp4) || !existsSync(cuesFile)) {
  throw new Error(`先に render-wheel.mjs --lang ${lang} を実行してください`);
}
const { duration, cues } = JSON.parse(readFileSync(cuesFile, 'utf8'));

const gainMap = {
  wheel_open: -6,
  petal_tick: -5,
  submenu_fan: -4,
  snap_land: -3,
  arrange_grid: -3,
  pin_pop: -4,
  logo_chime: -4,
};

const inputs = ['-y', '-i', silentMp4, '-i', bgmFile];
const filters = [];
const sfxLabels = [];

cues.forEach((c, idx) => {
  const file = resolve(sfxDir, `${c.name}.mp3`);
  if (!existsSync(file)) throw new Error(`SFX not found: ${file}`);
  const inputIdx = 2 + idx;
  inputs.push('-i', file);
  const delayMs = Math.max(0, Math.round(c.t * 1000));
  const gain = gainMap[c.name] ?? -4;
  const lbl = `s${idx}`;
  filters.push(`[${inputIdx}:a]aformat=sample_fmts=fltp:sample_rates=44100:channel_layouts=stereo,volume=${gain}dB,adelay=${delayMs}|${delayMs}[${lbl}]`);
  sfxLabels.push(`[${lbl}]`);
});

filters.push(`${sfxLabels.join('')}amix=inputs=${sfxLabels.length}:normalize=0:dropout_transition=0,alimiter=limit=0.92[sfx]`);
const fadeOutStart = Math.max(0, duration - 2.2).toFixed(2);
filters.push(`[1:a]atrim=0:${duration.toFixed(2)},asetpts=PTS-STARTPTS,volume=-14dB,afade=t=in:st=0:d=1.0,afade=t=out:st=${fadeOutStart}:d=2.2[bgm]`);
filters.push(`[bgm][sfx]amix=inputs=2:normalize=0:dropout_transition=0,alimiter=limit=0.95[aout]`);

mkdirSync(outDir, { recursive: true });
const args = [
  ...inputs,
  '-filter_complex', filters.join(';'),
  '-map', '0:v:0',
  '-map', '[aout]',
  '-c:v', 'copy',
  '-c:a', 'aac', '-b:a', '192k',
  '-t', duration.toFixed(2),
  '-movflags', '+faststart',
  finalMp4,
];

const r = spawnSync('ffmpeg', args, { stdio: 'inherit' });
if (r.status !== 0) throw new Error('ffmpeg mix failed');
console.log(`Mixed final video: ${finalMp4}`);
