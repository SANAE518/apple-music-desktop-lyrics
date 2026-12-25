import fs from 'node:fs';
import path from 'node:path';

const srcDir = path.resolve('node_modules/kuromoji/dict');
const dstDir = path.resolve('public/dict');

if (!fs.existsSync(srcDir)) {
  console.warn('[copy-dict] kuromoji/dict not found at', srcDir);
  process.exit(0);
}

fs.mkdirSync(dstDir, { recursive: true });
for (const file of fs.readdirSync(srcDir)) {
  fs.copyFileSync(path.join(srcDir, file), path.join(dstDir, file));
}
console.log('[copy-dict] Copied kuromoji dictionary files to public/dict');
