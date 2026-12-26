// ElevenLabs Sound Effects API でスナップホイール紹介動画用の効果音 7 音を生成する。
import { mkdirSync, writeFileSync, existsSync } from 'node:fs';
import { resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const outDir = resolve(here, 'audio', 'sfx');
mkdirSync(outDir, { recursive: true });

const apiKey = process.env.ELEVENLABS_API_KEY;
if (!apiKey) {
  throw new Error('ELEVENLABS_API_KEY が設定されていません');
}

const sounds = {
  wheel_open: {
    prompt: 'A soft airy modern UI radial menu bloom sound, subtle clean upward shimmer, short and minimal, dry, no music, no voice',
    duration: 0.6,
    influence: 0.55,
  },
  petal_tick: {
    prompt: 'A crisp tiny precision rotary dial detent click, tactile soft mechanical tick, very short, clean, dry, no reverb',
    duration: 0.5,
    influence: 0.65,
  },
  submenu_fan: {
    prompt: 'Three delicate paper-light UI cards fanning open smoothly in quick succession, soft airy swoosh, clean and modern, no music',
    duration: 0.6,
    influence: 0.55,
  },
  snap_land: {
    prompt: 'A soft magnetic click as a smooth flat window settles neatly into place, subtle muted thud with a gentle crisp snap, dry',
    duration: 0.5,
    influence: 0.6,
  },
  arrange_grid: {
    prompt: 'Four light cards gliding smoothly into a neat grid in quick succession, soft airy whooshes ending in gentle crisp taps, clean',
    duration: 1.2,
    influence: 0.55,
  },
  pin_pop: {
    prompt: 'A tiny bright minimalist glassy tap with a soft positive tone, like pinning a neat UI badge, clean, dry, short',
    duration: 0.5,
    influence: 0.6,
  },
  logo_chime: {
    prompt: 'A warm minimalist two-note chime logo sting, calm modern software brand ending with a gentle airy shimmer tail, no voice',
    duration: 1.8,
    influence: 0.5,
  },
};

for (const [name, cfg] of Object.entries(sounds)) {
  const target = resolve(outDir, `${name}.mp3`);
  if (existsSync(target) && !process.argv.includes('--force')) {
    console.log(`skip (exists): ${name}.mp3`);
    continue;
  }
  console.log(`generating: ${name}.mp3 (${cfg.duration}s)`);
  const res = await fetch('https://api.elevenlabs.io/v1/sound-generation?output_format=mp3_44100_128', {
    method: 'POST',
    headers: {
      'xi-api-key': apiKey,
      'Content-Type': 'application/json',
    },
    body: JSON.stringify({
      text: cfg.prompt,
      duration_seconds: cfg.duration,
      prompt_influence: cfg.influence,
      model_id: 'eleven_text_to_sound_v2',
    }),
  });
  if (!res.ok) {
    const err = await res.text();
    throw new Error(`ElevenLabs SFX failed (${name}): ${res.status} ${err}`);
  }
  const buf = Buffer.from(await res.arrayBuffer());
  writeFileSync(target, buf);
  console.log(`saved: ${name}.mp3 (${buf.length} bytes)`);
}
console.log('ALL WHEEL SFX READY');
