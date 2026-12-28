export type LayoutMode = 'dock-left' | 'dock-right' | 'floating';
export type BackdropStyle = 'normal' | 'clear' | 'opaque' | 'blur' | 'acrylic';
export type AnimationMode = 'fluid' | 'smooth';
export type FrameRateMode = 60 | 120;
export type ScreenSide = 'left' | 'right';
export type TextAlignMode = 'auto' | 'mirror' | 'left' | 'center' | 'right';

export type DefaultLyricsSource = 'amll-db' | 'apple-api' | 'netease' | 'qq' | 'lrclib' | string;

export interface CustomLyricsSourceConfig {
  id: string;
  name: string;
  urlTemplate: string;
  format: 'auto' | 'ttml' | 'lrc' | 'json';
  jsonLyricPath?: string;
  jsonTranslationPath?: string;
  jsonRomajiPath?: string;
  headers?: Record<string, string>;
  enabled: boolean;
  priority: number;
}

export interface AppConfig {
  configVersion?: number;
  layoutMode: LayoutMode;
  screenSide?: ScreenSide;
  dockWidthPercent: number;
  defaultLyricsSource?: DefaultLyricsSource;
  customLyricsSources?: CustomLyricsSourceConfig[];
  floatingX: number;
  floatingY: number;
  floatingWidth: number;
  floatingHeight: number;
  monitorDeviceName: string;
  lastDpi: number;
  alwaysOnTop: boolean;
  clickThrough: boolean;
  autoStart: boolean;
  backdropStyle: BackdropStyle;
  normalColor: string;
  clearColor: string;
  opaqueColor: string;
  blurColor: string;
  acrylicColor: string;
  blurStrength: number;
  useSystemAccent: boolean;
  systemAccentHex: string;
  customColorSlots: string[];
  customColorSlotCursor: number;
  cornerRadius: number;
  textShadowIntensity: number;
  fontSize: number;
  animationMode: AnimationMode;
  frameRateMode: FrameRateMode;
  autoCheckUpdates?: boolean;
  enableBlurDepth: boolean;
  enableSpring: boolean;
  enableScale: boolean;
  textAlign: TextAlignMode;
  showRomaji: boolean;
  showTranslation: boolean;
  autoRomajiFallback: boolean;
  enableOnlineComplement: boolean;
  autoCalibrateLatency: boolean;
  globalOffsetMs: number;
  songOffsetsMs: Record<string, number>;
  hasAppleMusicToken?: boolean;
  appleStorefront?: string;
}

export interface CacheStats {
  cacheBytes: number;
  backupCount: number;
}

export interface SettingsWindowState {
  maximized: boolean;
}

export interface AppMetaInfo {
  version: string;
  repoUrl: string;
  logsDir: string;
  changelogMarkdown?: string;
}

export interface WindowMetricsInfo {
  monitorWidthPx: number;
  monitorHeightPx: number;
  maxWidthPx: number;
  maxHeightPx: number;
  currentWidthPx: number;
  currentHeightPx: number;
  isTaskbarAutoHide: boolean;
}

export interface UpdateStateInfo {
  status: 'idle' | 'checking' | 'up-to-date' | 'available' | 'downloading' | 'installing' | 'error';
  currentVersion: string;
  latestVersion?: string | null;
  releaseNotes?: string | null;
  publishedAt?: string | null;
  downloadUrl?: string | null;
  sha256?: string | null;
  releasePageUrl?: string | null;
  progressPercent: number;
  message: string;
}

export interface CrashReportInfo {
  fileName: string;
  fullPath: string;
  timestamp?: string;
  source?: string;
}

export interface AutoCalibrationStatus {
  state: 'idle' | 'listening' | 'calibrated' | 'low-confidence' | 'disabled' | 'unavailable';
  songKey: string;
  lyricSource?: string;
  audioDeviceName?: string;
  rawEstimatedOffsetMs?: number;
  suggestedOffsetMs: number;
  appliedOffsetMs: number;
  learnedBiasMs?: number;
  learnedSamples?: number;
  confidence: number;
  endpointLatencyMs: number;
  canFeedback?: boolean;
  feedbackState?: '' | 'accurate' | 'faster' | 'slower';
  feedbackMessage?: string;
  message: string;
}

export interface PlaybackSnapshot {
  hasSession: boolean;
  isAppleMusic: boolean;
  sourceAppId: string;
  isPlaying: boolean;
  playbackStatus: string;
  title: string;
  artist: string;
  album: string;
  albumArtist: string;
  songKey: string;
  positionMs: number;
  durationMs: number;
  anchorUnixMs: number;
  isSeek?: boolean;
  coverDataUrl?: string | null;
}

export interface LyricWordDto {
  startTime: number;
  endTime: number;
  word: string;
}

export interface LyricLineDto {
  key: string;
  startTime: number;
  endTime: number;
  original: string;
  words: LyricWordDto[];
  romanLyric: string;
  translatedLyric: string;
  isBG: boolean;
  isDuet: boolean;
  agent?: string;
}

export interface LyricDocumentDto {
  requestId?: number;
  songKey: string;
  primarySource: string;
  translationSource?: string | null;
  romajiSource?: string | null;
  catalogId?: string | null;
  language?: string | null;
  hasWordTiming: boolean;
  hasTranslation: boolean;
  hasRomaji: boolean;
  needsRomajiFallback: boolean;
  lines: LyricLineDto[];
  statusMessage: string;
  cacheVersion?: number;
  isFinal?: boolean;
}

export interface LyricSearchCandidate {
  source: string;
  id: string;
  title: string;
  artist: string;
  album: string;
  durationMs: number;
  hasWordTiming: boolean;
  hasTranslation: boolean;
  hasRomaji: boolean;
  preview?: string | null;
  extraPayload?: string | null;
}

export const DEFAULT_CONFIG: AppConfig = {
  configVersion: 8,
  layoutMode: 'dock-right',
  screenSide: 'right',
  dockWidthPercent: 24,
  defaultLyricsSource: 'amll-db',
  customLyricsSources: [],
  floatingX: 100,
  floatingY: 80,
  floatingWidth: 460,
  floatingHeight: 820,
  monitorDeviceName: '',
  lastDpi: 96,
  alwaysOnTop: true,
  clickThrough: false,
  autoStart: false,
  backdropStyle: 'normal',
  normalColor: '#CC18181C',
  clearColor: '#00000000',
  opaqueColor: '#FF18181C',
  blurColor: '#2418181E',
  acrylicColor: '#781A1A22',
  blurStrength: 50,
  useSystemAccent: false,
  systemAccentHex: '#FA243C',
  customColorSlots: ['', '', '', '', ''],
  customColorSlotCursor: 0,
  cornerRadius: 0,
  textShadowIntensity: 0.75,
  fontSize: 26,
  animationMode: 'fluid',
  frameRateMode: 60,
  autoCheckUpdates: true,
  enableBlurDepth: true,
  enableSpring: true,
  enableScale: true,
  textAlign: 'auto',
  showRomaji: true,
  showTranslation: true,
  autoRomajiFallback: true,
  enableOnlineComplement: true,
  autoCalibrateLatency: true,
  globalOffsetMs: 0,
  songOffsetsMs: {},
  hasAppleMusicToken: false,
  appleStorefront: '',
};

export function resolveEffectiveAlign(cfg: AppConfig): 'left' | 'center' | 'right' {
  if (cfg.textAlign === 'left' || cfg.textAlign === 'center' || cfg.textAlign === 'right') {
    return cfg.textAlign;
  }
  const side: ScreenSide =
    cfg.screenSide || (cfg.layoutMode === 'dock-left' ? 'left' : 'right');
  if (cfg.textAlign === 'mirror') {
    return side === 'right' ? 'left' : 'right';
  }
  return side === 'right' ? 'right' : 'left';
}

export function applyBrightnessAndAlpha(
  accentHex: string,
  referenceArgbHex: string,
  forceOpaque = false
): string {
  const ref = argbHexToRgba(referenceArgbHex);
  const acc = argbHexToRgba(accentHex || '#0078D4');
  const refV = Math.max(ref.r, ref.g, ref.b) / 255;
  const accMax = Math.max(acc.r, acc.g, acc.b) / 255;
  const scale = accMax > 0.001 ? Math.max(0.04, Math.min(1, refV / accMax)) : 0.15;
  const toHex = (n: number) =>
    Math.max(0, Math.min(255, Math.round(n)))
      .toString(16)
      .padStart(2, '0')
      .toUpperCase();
  const rgbHex = `#${toHex(acc.r * scale)}${toHex(acc.g * scale)}${toHex(acc.b * scale)}`;
  return rgbaToArgbHex(rgbHex, forceOpaque ? 255 : ref.alpha255);
}

export function getActiveArgb(cfg: AppConfig): string {
  switch (cfg.backdropStyle) {
    case 'clear': return cfg.clearColor;
    case 'opaque': return cfg.opaqueColor;
    case 'blur': return cfg.blurColor;
    case 'acrylic': return cfg.acrylicColor;
    default: return cfg.normalColor;
  }
}

export function getEffectiveArgb(cfg: AppConfig): string {
  const raw = getActiveArgb(cfg);
  if (!cfg.useSystemAccent || cfg.backdropStyle === 'normal' || cfg.backdropStyle === 'clear') {
    return raw;
  }
  return applyBrightnessAndAlpha(
    cfg.systemAccentHex || '#0078D4',
    raw,
    cfg.backdropStyle === 'opaque'
  );
}

export function argbHexToRgba(hex: string): { r: number; g: number; b: number; a: number; hexRgb: string; alpha255: number } {
  const clean = (hex || '#CC18181C').replace('#', '').trim();
  let a = 204, r = 24, g = 24, b = 28;
  if (clean.length === 8) {
    a = parseInt(clean.slice(0, 2), 16);
    r = parseInt(clean.slice(2, 4), 16);
    g = parseInt(clean.slice(4, 6), 16);
    b = parseInt(clean.slice(6, 8), 16);
  } else if (clean.length === 6) {
    a = 255;
    r = parseInt(clean.slice(0, 2), 16);
    g = parseInt(clean.slice(2, 4), 16);
    b = parseInt(clean.slice(4, 6), 16);
  }
  if (!Number.isFinite(a)) a = 204;
  if (!Number.isFinite(r)) r = 24;
  if (!Number.isFinite(g)) g = 24;
  if (!Number.isFinite(b)) b = 28;
  const toHex = (n: number) => Math.max(0, Math.min(255, Math.round(n))).toString(16).padStart(2, '0').toUpperCase();
  return {
    r, g, b,
    a: +(a / 255).toFixed(3),
    alpha255: a,
    hexRgb: `#${toHex(r)}${toHex(g)}${toHex(b)}`,
  };
}

export function rgbaToArgbHex(hexRgb: string, alpha255: number): string {
  const rgb = hexRgb.replace('#', '').padStart(6, '0').slice(0, 6).toUpperCase();
  const a = Math.max(0, Math.min(255, Math.round(alpha255))).toString(16).padStart(2, '0').toUpperCase();
  return `#${a}${rgb}`;
}

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B';
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
}
