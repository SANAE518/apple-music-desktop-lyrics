import Kuroshiro from 'kuroshiro';
import KuromojiAnalyzer from 'kuroshiro-analyzer-kuromoji';
import type { LyricDocumentDto } from '../types';

const JAPANESE_REGEX = /[\u3040-\u309F\u30A0-\u30FF]/;
const MAX_ROMAJI_CACHE_ENTRIES = 800;

let kuroshiroPromise: Promise<Kuroshiro> | null = null;
const lineCache = new Map<string, string>();

async function getKuroshiro(): Promise<Kuroshiro> {
  if (!kuroshiroPromise) {
    kuroshiroPromise = (async () => {
      const k = new Kuroshiro();
      const analyzer = new KuromojiAnalyzer({ dictPath: '/dict/' });
      await k.init(analyzer);
      return k;
    })().catch((err) => {
      kuroshiroPromise = null;
      throw err;
    });
  }
  return kuroshiroPromise;
}

export function warmupKuroshiro(): void {
  void getKuroshiro().catch(() => {});
}

export function clearRomajiCache(): void {
  lineCache.clear();
}

export function hasJapaneseKana(text: string): boolean {
  return JAPANESE_REGEX.test(text);
}

export async function convertLineToRomaji(line: string): Promise<string> {
  const trimmed = line.trim();
  if (!trimmed || !hasJapaneseKana(trimmed)) return '';

  const cached = lineCache.get(trimmed);
  if (cached !== undefined) {
    // True LRU: refresh entry recency on cache hit
    lineCache.delete(trimmed);
    lineCache.set(trimmed, cached);
    return cached;
  }

  try {
    const k = await getKuroshiro();
    const raw = await k.convert(trimmed, {
      to: 'romaji',
      mode: 'spaced',
      romajiSystem: 'hepburn',
    });
    const cleaned = raw.replace(/\s+/g, ' ').trim();
    if (lineCache.size >= MAX_ROMAJI_CACHE_ENTRIES) {
      const oldestKey = lineCache.keys().next().value;
      if (oldestKey !== undefined) lineCache.delete(oldestKey);
    }
    lineCache.set(trimmed, cleaned);
    return cleaned;
  } catch (err) {
    console.warn('[romajiService] conversion failed:', err);
    return '';
  }
}

export async function enrichDocumentWithRomaji(doc: LyricDocumentDto): Promise<LyricDocumentDto> {
  if (doc.hasRomaji || !doc.needsRomajiFallback || doc.lines.length === 0) {
    return doc;
  }

  let convertedCount = 0;
  const enrichedLines = await Promise.all(
    doc.lines.map(async (line) => {
      if (line.romanLyric && line.romanLyric.trim().length > 0) return line;
      if (!hasJapaneseKana(line.original)) return line;
      const romaji = await convertLineToRomaji(line.original);
      if (romaji) {
        convertedCount++;
        return { ...line, romanLyric: romaji };
      }
      return line;
    })
  );

  if (convertedCount === 0) return doc;

  return {
    ...doc,
    lines: enrichedLines,
    hasRomaji: true,
    romajiSource: 'kuroshiro',
    needsRomajiFallback: false,
    statusMessage: doc.statusMessage.includes('罗马音')
      ? doc.statusMessage
      : `${doc.statusMessage} · 本地罗马音`,
  };
}
