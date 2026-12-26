// スナップホイール紹介動画を 1920x1080 60fps で書き出す (日英対応)
// 使い方: node wheel/render-wheel.mjs --lang ja|en [--still 4.5,8.5,13.2]
import { chromium } from 'playwright-core';
import { mkdirSync, rmSync, existsSync, writeFileSync } from 'node:fs';
import { resolve, dirname } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { spawnSync } from 'node:child_process';

const here = dirname(fileURLToPath(import.meta.url));
const arg = (name, def) => { const i = process.argv.indexOf(`--${name}`); return i > 0 ? process.argv[i + 1] : def; };
const lang = arg('lang', 'ja');
if (!['en', 'ja'].includes(lang)) throw new Error('--lang は en か ja');
const fps = Number(arg('fps', 60));
const stills = arg('still', null)?.split(',').map(Number);
const out = resolve(here, 'out', lang);
const frames = resolve(out, 'frames');
const stillDir = resolve(out, 'stills');

const chrome = [
  'C:/Program Files/Google/Chrome/Application/chrome.exe',
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
].find(existsSync);
if (!chrome) throw new Error('Chrome か Edge が見つからない');

rmSync(frames, { recursive: true, force: true });
mkdirSync(frames, { recursive: true });
if (stills) {
  rmSync(stillDir, { recursive: true, force: true });
  mkdirSync(stillDir, { recursive: true });
}

const browser = await chromium.launch({ executablePath: chrome, args: ['--font-render-hinting=none'] });
const page = await browser.newPage({ viewport: { width: 1920, height: 1080 }, deviceScaleFactor: 1, colorScheme: 'light' });
page.on('pageerror', (e) => console.error('pageerror', e.message));

await page.goto(`${pathToFileURL(resolve(here, 'wheel-film.html')).href}?lang=${lang}`);
await page.waitForFunction(() => window.__duration);
await page.evaluate(() => document.fonts.ready);
await page.waitForTimeout(250);

const duration = await page.evaluate(() => window.__duration);
const total = Math.round(duration * fps);
const want = stills ? new Set(stills.map((s) => Math.round(s * fps))) : null;
const lastWanted = want ? Math.max(...want) : 0;

for (let i = 0; i < total; i++) {
  await page.evaluate((ms) => window.__tick(ms), 1000 / fps);
  if (want) {
    if (want.has(i + 1)) {
      writeFileSync(resolve(stillDir, `${((i + 1) / fps).toFixed(2)}.png`), await page.screenshot({ type: 'png' }));
    }
    if (i + 1 >= lastWanted) break;
    continue;
  }
  const buf = await page.screenshot({ type: 'jpeg', quality: 94 });
  writeFileSync(resolve(frames, `${String(i).padStart(5, '0')}.jpg`), buf);
  if (i % 180 === 0) console.log(`[${lang}] frame ${i}/${total}`);
}

const cues = await page.evaluate(() => window.__cues);
await browser.close();

if (stills) {
  console.log(`stills saved: ${stillDir}`);
  process.exit(0);
}

writeFileSync(resolve(out, 'cues.json'), JSON.stringify({ duration, fps, lang, cues }, null, 2));

const run = (args) => {
  const r = spawnSync('ffmpeg', args, { stdio: 'inherit' });
  if (r.status !== 0) throw new Error('ffmpeg failed');
};
run([
  '-y', '-framerate', String(fps), '-i', resolve(frames, '%05d.jpg'),
  '-vf', 'scale=out_color_matrix=bt709:out_range=tv',
  '-colorspace', 'bt709', '-color_primaries', 'bt709', '-color_trc', 'bt709',
  '-c:v', 'libx264', '-preset', 'medium', '-crf', '19', '-pix_fmt', 'yuv420p',
  '-movflags', '+faststart', '-an', resolve(out, `snapwell-wheel-${lang}-silent.mp4`),
]);
run([
  '-y', '-i', resolve(out, `snapwell-wheel-${lang}-silent.mp4`),
  '-ss', '4.6', '-frames:v', '1', '-update', '1', '-q:v', '2',
  resolve(out, `poster-wheel-${lang}.jpg`),
]);
rmSync(frames, { recursive: true, force: true });
console.log(`Rendered silent video: snapwell-wheel-${lang}-silent.mp4 (${cues.length} cues)`);
