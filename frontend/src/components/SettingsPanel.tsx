import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Pin,
  Lock,
  Sparkles,
  Zap,
  Trash2,
  RotateCcw,
  Download,
  Upload,
  LogIn,
  CheckCircle2,
  Unlink,
  AlertTriangle,
  Activity,
  Rewind,
  Check,
  FastForward,
  FolderOpen,
  ExternalLink,
  RefreshCw,
  Copy,
  Mail,
  FileText,
  X,
  Plus,
  Pencil,
  ArrowUp,
  ArrowDown,
  Globe,
} from 'lucide-react';
import {
  formatBytes,
  getActiveArgb,
  type AnimationMode,
  type AppConfig,
  type AppMetaInfo,
  type AutoCalibrationStatus,
  type BackdropStyle,
  type CacheStats,
  type CustomLyricsSourceConfig,
  type DefaultLyricsSource,
  type LayoutMode,
  type PlaybackSnapshot,
  type UpdateStateInfo,
  type WindowMetricsInfo,
} from '../types';
import { postToHost } from '../bridge';
import { clearRomajiCache } from '../services/romajiService';
import { ColorWheelPicker } from './ColorWheelPicker';
import { ToggleSwitch } from './ToggleSwitch';
import authorAvatar from '../assets/author-avatar.jpg';
import authorVoiceUrl from '../assets/kagamisamalove.mp3';

export type SettingsCategory = 'appearance' | 'lyrics' | 'sources' | 'maintenance' | 'about';

interface SettingsPanelProps {
  activeCategory: SettingsCategory;
  config: AppConfig;
  playback: PlaybackSnapshot | null;
  cacheStats: CacheStats;
  autoCalStatus: AutoCalibrationStatus | null;
  appMeta: AppMetaInfo;
  windowMetrics: WindowMetricsInfo;
  updateState: UpdateStateInfo;
  onNotify?: (message: string) => void;
}

// v1.6.1 Req #2: Factory default source order -> AMLL word-by-word FIRST, then Apple Official, then NetEase/QQ/LRCLIB
const DEFAULT_SOURCE_OPTIONS: { id: DefaultLyricsSource; label: string }[] = [
  { id: 'amll-db', label: 'AMLL 逐字' },
  { id: 'apple-api', label: 'Apple 官方' },
  { id: 'netease', label: '网易云' },
  { id: 'qq', label: 'QQ 音乐' },
  { id: 'lrclib', label: 'LRCLIB' },
];

interface CustomSourceDraft {
  id: string;
  name: string;
  urlTemplate: string;
  format: 'auto' | 'ttml' | 'lrc' | 'json';
  jsonLyricPath: string;
  jsonTranslationPath: string;
  jsonRomajiPath: string;
  headersText: string;
  enabled: boolean;
}

function headersObjToText(headers?: Record<string, string>): string {
  if (!headers) return '';
  return Object.entries(headers)
    .map(([k, v]) => `${k}: ${v}`)
    .join('\n');
}

function headersTextToObj(text: string): Record<string, string> {
  const result: Record<string, string> = {};
  for (const rawLine of text.split(/\r?\n/)) {
    const idx = rawLine.indexOf(':');
    if (idx <= 0) continue;
    const k = rawLine.slice(0, idx).trim();
    const v = rawLine.slice(idx + 1).trim();
    if (k) result[k] = v;
  }
  return result;
}

interface ChangelogEntry {
  title: string;
  summary?: string;
  groups: { heading: string; items: string[] }[];
}

function parseChangelogMarkdown(raw: string): ChangelogEntry[] {
  if (!raw || !raw.trim()) return [];
  const lines = raw.replace(/\r\n/g, '\n').split('\n');
  const entries: ChangelogEntry[] = [];
  let current: ChangelogEntry | null = null;
  let currentGroup: { heading: string; items: string[] } | null = null;

  for (const rawLine of lines) {
    const line = rawLine.trim();
    if (!line || line === '---' || line.startsWith('# ')) continue;
    if (line.startsWith('## ')) {
      current = { title: line.slice(3).trim(), groups: [] };
      entries.push(current);
      currentGroup = null;
    } else if (line.startsWith('### ') && current) {
      currentGroup = { heading: line.slice(4).trim(), items: [] };
      current.groups.push(currentGroup);
    } else if (line.startsWith('> ') && current) {
      current.summary = line.slice(2).trim();
    } else if (line.startsWith('- ') && current) {
      if (!currentGroup) {
        currentGroup = { heading: '', items: [] };
        current.groups.push(currentGroup);
      }
      currentGroup.items.push(line.slice(2).trim());
    }
  }
  return entries;
}

function renderCodeOnly(text: string): React.ReactNode {
  const parts = text.split(/(`[^`]+`)/g);
  return parts.map((part, idx) => {
    if (part.startsWith('`') && part.endsWith('`')) {
      return <code key={idx}>{part.slice(1, -1)}</code>;
    }
    return <React.Fragment key={idx}>{part}</React.Fragment>;
  });
}

function renderInlineMarkdown(text: string): React.ReactNode {
  const parts = text.split(/(\*\*[^*]+\*\*)/g);
  return parts.map((part, idx) => {
    if (part.startsWith('**') && part.endsWith('**')) {
      return <strong key={idx}>{renderCodeOnly(part.slice(2, -2))}</strong>;
    }
    return <React.Fragment key={idx}>{renderCodeOnly(part)}</React.Fragment>;
  });
}

const BACKDROP_OPTIONS: { id: BackdropStyle; label: string }[] = [
  { id: 'normal', label: '正常' },
  { id: 'clear', label: '透明' },
  { id: 'opaque', label: '不透明' },
  { id: 'blur', label: '模糊' },
  { id: 'acrylic', label: '亚克力' },
];

const LAYOUT_OPTIONS: { id: LayoutMode; label: string }[] = [
  { id: 'dock-left', label: '左侧停靠' },
  { id: 'dock-right', label: '右侧停靠' },
  { id: 'floating', label: '自由浮动' },
];

const ANIM_OPTIONS: { id: AnimationMode; label: string; desc: string }[] = [
  { id: 'fluid', label: 'Apple 流体动效', desc: '逐字渐变 · 弹簧滚动 · 景深模糊' },
  { id: 'smooth', label: '平稳无跳动', desc: '零模糊 · 极低 GPU 占用' },
];

function calcPercent(value: number, min: number, max: number): number {
  if (max <= min) return 0;
  const clamped = Math.max(min, Math.min(max, value));
  return Math.round(((clamped - min) / (max - min)) * 100);
}

export const SettingsPanel: React.FC<SettingsPanelProps> = ({
  activeCategory,
  config,
  playback,
  cacheStats,
  autoCalStatus,
  appMeta,
  windowMetrics,
  updateState,
  onNotify,
}) => {
  const [confirmMode, setConfirmMode] = useState<'none' | 'clear-cache' | 'reset-all'>('none');
  const [changelogOpen, setChangelogOpen] = useState(false);
  const [resetTrackRecords, setResetTrackRecords] = useState(false);
  const [showManualToken, setShowManualToken] = useState(false);
  const [manualTokenInput, setManualTokenInput] = useState('');
  const [copiedKey, setCopiedKey] = useState<string | null>(null);
  const [customSourceDraft, setCustomSourceDraft] = useState<CustomSourceDraft | null>(null);
  const [customSourceError, setCustomSourceError] = useState('');
  const [authorBubbleVisible, setAuthorBubbleVisible] = useState(false);
  const authorAudioRef = useRef<HTMLAudioElement | null>(null);
  const authorAudioPlayingRef = useRef(false);
  const authorAudioCleanupRef = useRef<(() => void) | null>(null);

  const stopAuthorVoice = useCallback(() => {
    if (authorAudioCleanupRef.current) {
      authorAudioCleanupRef.current();
      authorAudioCleanupRef.current = null;
    }
    const audio = authorAudioRef.current;
    if (audio) {
      try {
        audio.pause();
        audio.currentTime = 0;
        audio.src = '';
      } catch {
        // Ignore
      }
      authorAudioRef.current = null;
    }
    authorAudioPlayingRef.current = false;
    setAuthorBubbleVisible(false);
  }, []);

  const handleAuthorAvatarClick = useCallback(() => {
    if (authorAudioPlayingRef.current) return;
    authorAudioPlayingRef.current = true;
    setAuthorBubbleVisible(true);

    const audio = new Audio(authorVoiceUrl);
    audio.preload = 'auto';
    authorAudioRef.current = audio;

    const finish = () => {
      if (authorAudioRef.current === audio) {
        stopAuthorVoice();
      }
    };

    audio.addEventListener('ended', finish);
    audio.addEventListener('error', finish);
    authorAudioCleanupRef.current = () => {
      audio.removeEventListener('ended', finish);
      audio.removeEventListener('error', finish);
    };

    try {
      const playPromise = audio.play();
      if (playPromise && typeof playPromise.catch === 'function') {
        playPromise.catch(() => {
          finish();
        });
      }
    } catch {
      finish();
    }
  }, [stopAuthorVoice]);

  useEffect(() => {
    if (activeCategory !== 'about') {
      stopAuthorVoice();
    }
  }, [activeCategory, stopAuthorVoice]);

  useEffect(() => {
    const onWindowHide = () => stopAuthorVoice();
    window.addEventListener('pagehide', onWindowHide);
    window.addEventListener('beforeunload', onWindowHide);
    return () => {
      window.removeEventListener('pagehide', onWindowHide);
      window.removeEventListener('beforeunload', onWindowHide);
      stopAuthorVoice();
    };
  }, [stopAuthorVoice]);

  // v1.6 (P0 #2): requestAnimationFrame coalesced preview + clean commit on pointer-up (eliminates slider stutter!)
  const pendingPreviewRef = useRef<Record<string, unknown> | null>(null);
  const lastPreviewRef = useRef<Record<string, unknown> | null>(null);
  const previewRafRef = useRef<number>(0);

  const patch = useCallback((obj: Record<string, unknown>) => {
    postToHost('update-config', obj);
  }, []);

  const patchPreview = useCallback((obj: Record<string, unknown>) => {
    pendingPreviewRef.current = { ...(pendingPreviewRef.current || {}), ...obj };
    lastPreviewRef.current = { ...(lastPreviewRef.current || {}), ...obj };
    if (!previewRafRef.current) {
      previewRafRef.current = requestAnimationFrame(() => {
        previewRafRef.current = 0;
        const batch = pendingPreviewRef.current;
        pendingPreviewRef.current = null;
        if (batch) {
          postToHost('update-config', { ...batch, __preview: true });
        }
      });
    }
  }, []);

  const commitPreview = useCallback(() => {
    if (previewRafRef.current) {
      cancelAnimationFrame(previewRafRef.current);
      previewRafRef.current = 0;
    }
    const merged = {
      ...(lastPreviewRef.current || {}),
      ...(pendingPreviewRef.current || {}),
    };
    pendingPreviewRef.current = null;
    lastPreviewRef.current = null;
    if (Object.keys(merged).length > 0) {
      postToHost('update-config', { ...merged, __preview: false });
    }
  }, []);

  useEffect(() => {
    return () => {
      if (previewRafRef.current) cancelAnimationFrame(previewRafRef.current);
    };
  }, []);

  const changelogEntries = useMemo(
    () => parseChangelogMarkdown(appMeta.changelogMarkdown || ''),
    [appMeta.changelogMarkdown]
  );

  const maxWidthPx = Math.max(260, Math.floor((windowMetrics.maxWidthPx || 960)));
  const maxHeightPx = Math.max(240, Math.floor((windowMetrics.maxHeightPx || 1080)));
  const clampedFloatingWidth = Math.max(260, Math.min(maxWidthPx, Math.round(config.floatingWidth || 460)));
  const clampedFloatingHeight = Math.max(240, Math.min(maxHeightPx, Math.round(config.floatingHeight || 820)));
  const clampedDockWidthPct = Math.max(18, Math.min(50, Math.round(config.dockWidthPercent || 24)));

  const handleCopyText = async (key: string, value: string, label: string) => {
    try {
      if (navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(value);
      } else {
        const ta = document.createElement('textarea');
        ta.value = value;
        ta.style.position = 'fixed';
        ta.style.opacity = '0';
        document.body.appendChild(ta);
        ta.select();
        document.execCommand('copy');
        document.body.removeChild(ta);
      }
      setCopiedKey(key);
      onNotify?.(`已复制${label}：${value}`);
      window.setTimeout(() => {
        setCopiedKey((prev) => (prev === key ? null : prev));
      }, 1800);
    } catch {
      onNotify?.(`复制失败，请手动选中：${value}`);
    }
  };

  const openExternal = (url: string) => {
    postToHost('open-external-url', { url });
  };

  useEffect(() => {
    postToHost('get-cache-stats');
  }, []);

  const activeArgb = getActiveArgb(config);
  const currentBlurStrength = Math.max(
    0,
    Math.min(100, Math.round(config.blurStrength ?? 50))
  );
  const blurStrengthLabel =
    currentBlurStrength === 0
      ? '无模糊'
      : currentBlurStrength <= 20
        ? '轻柔微糊'
        : currentBlurStrength <= 65
          ? '标准毛玻璃'
          : currentBlurStrength <= 85
            ? '深厚磨砂'
            : '强雾化';
  const showColorCustomizer =
    config.backdropStyle === 'opaque' ||
    config.backdropStyle === 'blur' ||
    config.backdropStyle === 'acrylic';

  const songKey = playback?.songKey || '';
  const currentSongOffset = songKey ? config.songOffsetsMs[songKey] || 0 : 0;

  const handleConfirmClearCache = () => {
    clearRomajiCache();
    postToHost('clear-cache', { resetTrackRecords });
    setConfirmMode('none');
  };

  const handleConfirmResetAll = () => {
    postToHost('reset-all-settings');
    setConfirmMode('none');
  };

  const handleSaveManualToken = () => {
    if (!manualTokenInput.trim()) return;
    postToHost('set-apple-token', { token: manualTokenInput.trim() });
    setManualTokenInput('');
    setShowManualToken(false);
  };

  const customSources = useMemo<CustomLyricsSourceConfig[]>(
    () => (config.customLyricsSources || []).slice().sort((a, b) => (a.priority ?? 100) - (b.priority ?? 100)),
    [config.customLyricsSources]
  );

  const allSourceOptions = useMemo(() => {
    const enabledCustom = customSources
      .filter((s) => s.enabled && s.id && s.name)
      .map((s) => ({ id: s.id as DefaultLyricsSource, label: s.name }));
    return [...DEFAULT_SOURCE_OPTIONS, ...enabledCustom];
  }, [customSources]);

  const commitCustomSources = (nextList: CustomLyricsSourceConfig[]) => {
    const normalized = nextList.map((s, i) => ({ ...s, priority: i + 1 }));
    patch({ customLyricsSources: normalized });
  };

  const openAddCustomSource = () => {
    setCustomSourceError('');
    setCustomSourceDraft({
      id: '',
      name: '',
      urlTemplate: '',
      format: 'auto',
      jsonLyricPath: '',
      jsonTranslationPath: '',
      jsonRomajiPath: '',
      headersText: '',
      enabled: true,
    });
  };

  const openEditCustomSource = (src: CustomLyricsSourceConfig) => {
    setCustomSourceError('');
    setCustomSourceDraft({
      id: src.id,
      name: src.name,
      urlTemplate: src.urlTemplate,
      format: src.format || 'auto',
      jsonLyricPath: src.jsonLyricPath || '',
      jsonTranslationPath: src.jsonTranslationPath || '',
      jsonRomajiPath: src.jsonRomajiPath || '',
      headersText: headersObjToText(src.headers),
      enabled: src.enabled !== false,
    });
  };

  const handleSaveCustomSource = () => {
    if (!customSourceDraft) return;
    const name = customSourceDraft.name.trim();
    const urlTemplate = customSourceDraft.urlTemplate.trim();
    if (!name) {
      setCustomSourceError('请输入自定义歌词源名称');
      return;
    }
    if (!/^https?:\/\//i.test(urlTemplate)) {
      setCustomSourceError('请求 URL 模板必须以 https:// 或 http:// 开头');
      return;
    }

    const nextItem: CustomLyricsSourceConfig = {
      id:
        customSourceDraft.id ||
        `custom-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 6)}`,
      name,
      urlTemplate,
      format: customSourceDraft.format || 'auto',
      jsonLyricPath: customSourceDraft.jsonLyricPath.trim(),
      jsonTranslationPath: customSourceDraft.jsonTranslationPath.trim(),
      jsonRomajiPath: customSourceDraft.jsonRomajiPath.trim(),
      headers: headersTextToObj(customSourceDraft.headersText),
      enabled: customSourceDraft.enabled,
      priority: customSources.length + 1,
    };

    const existsIdx = customSources.findIndex((s) => s.id === nextItem.id);
    const nextList =
      existsIdx >= 0
        ? customSources.map((s, i) => (i === existsIdx ? { ...nextItem, priority: i + 1 } : s))
        : [...customSources, nextItem];

    commitCustomSources(nextList);
    setCustomSourceDraft(null);
    setCustomSourceError('');
    onNotify?.(existsIdx >= 0 ? `已更新自定义歌词源「${name}」` : `已添加自定义歌词源「${name}」`);
  };

  const handleMoveCustomSource = (idx: number, delta: -1 | 1) => {
    const target = idx + delta;
    if (target < 0 || target >= customSources.length) return;
    const copy = customSources.slice();
    const [moved] = copy.splice(idx, 1);
    copy.splice(target, 0, moved);
    commitCustomSources(copy);
  };

  const handleDeleteCustomSource = (id: string, name: string) => {
    const next = customSources.filter((s) => s.id !== id);
    commitCustomSources(next);
    onNotify?.(`已删除自定义歌词源「${name}」`);
  };

  const canShowFeedback =
    Boolean(playback?.hasSession && playback.title) &&
    autoCalStatus?.state !== 'listening' &&
    Boolean(
      autoCalStatus?.canFeedback ||
        autoCalStatus?.state === 'calibrated' ||
        autoCalStatus?.state === 'low-confidence'
    );

  const storefrontLabel = config.appleStorefront
    ? `商店区 ${config.appleStorefront.toUpperCase()}`
    : '自动识别商店区';

  return (
    <div className="settings-standalone-shell" data-category={activeCategory}>
      <div className="settings-standalone-body" key={activeCategory}>
        {activeCategory === 'appearance' && (
          <>
            <section className="settings-card">
              <div className="settings-card-head">
                <h4>背景材质</h4>
                <span className="settings-card-sub">调整主歌词窗口的底色与通透效果</span>
              </div>

              <div className="segmented-grid cols-5">
                {BACKDROP_OPTIONS.map((b) => (
                  <button
                    key={b.id}
                    type="button"
                    className={`seg-btn ${config.backdropStyle === b.id ? 'active' : ''}`}
                    onClick={() => patch({ backdropStyle: b.id })}
                  >
                    {b.label}
                  </button>
                ))}
              </div>

              {config.backdropStyle === 'blur' && (
                <div className="slider-row blur-strength-row">
                  <div className="slider-label">
                    <span>模糊程度</span>
                    <span className="slider-val-badge">
                      {currentBlurStrength}% · {blurStrengthLabel}
                    </span>
                  </div>
                  <input
                    type="range"
                    min={0}
                    max={100}
                    step={1}
                    style={{ ['--pct' as string]: `${currentBlurStrength}%` }}
                    value={currentBlurStrength}
                    onChange={(e) => patchPreview({ blurStrength: Number(e.target.value) })}
                    onPointerUp={commitPreview}
                    onKeyUp={commitPreview}
                  />
                  <div className="slider-ticks">
                    <span>0% 无模糊</span>
                    <span>50% 标准毛玻璃</span>
                    <span>100% 强磨砂</span>
                  </div>
                </div>
              )}

              {showColorCustomizer && (
                <ColorWheelPicker
                  backdropStyle={config.backdropStyle}
                  activeArgb={activeArgb}
                  useSystemAccent={config.useSystemAccent}
                  systemAccentHex={config.systemAccentHex || '#0078D4'}
                  customColorSlots={config.customColorSlots || ['', '', '', '', '']}
                  onChangeArgb={(nextArgb) => patch({ activeArgb: nextArgb })}
                  onPreviewArgb={(nextArgb) => patchPreview({ activeArgb: nextArgb })}
                  onCommitArgb={commitPreview}
                  onToggleSystemAccent={(enable) => patch({ useSystemAccent: enable })}
                  onSaveColorSlot={(hexRgb) => postToHost('save-color-slot', { hexRgb })}
                />
              )}

              <div className="slider-row">
                <div className="slider-label">
                  <span>文字投影强度</span>
                  <span className="slider-val-badge">
                    {Math.round(config.textShadowIntensity * 100)}%
                  </span>
                </div>
                <input
                  type="range"
                  min={0}
                  max={1.5}
                  step={0.05}
                  style={{
                    ['--pct' as string]: `${calcPercent(config.textShadowIntensity, 0, 1.5)}%`,
                  }}
                  value={config.textShadowIntensity}
                  onChange={(e) => patchPreview({ textShadowIntensity: Number(e.target.value) })}
                  onPointerUp={commitPreview}
                  onKeyUp={commitPreview}
                />
                <div className="slider-ticks">
                  <span>无投影</span>
                  <span>透明模式推荐 70%–120%</span>
                  <span>强轮廓</span>
                </div>
              </div>
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>窗口布局与尺寸</h4>
                <span className="settings-card-sub">
                  全模式可调宽度（上限 50% 屏宽），停靠态高度自动适配任务栏
                </span>
              </div>

              <div className="segmented-grid cols-3">
                {LAYOUT_OPTIONS.map((opt) => (
                  <button
                    key={opt.id}
                    type="button"
                    className={`seg-btn ${config.layoutMode === opt.id ? 'active' : ''}`}
                    onClick={() => patch({ layoutMode: opt.id })}
                  >
                    {opt.label}
                  </button>
                ))}
              </div>

              {config.layoutMode !== 'floating' ? (
                <div className="slider-row">
                  <div className="slider-label">
                    <span>窗口宽度（支持拖拽边缘调宽）</span>
                    <span className="slider-val-badge">
                      {clampedDockWidthPct}% · 上限 50%
                    </span>
                  </div>
                  <input
                    type="range"
                    min={18}
                    max={50}
                    step={1}
                    style={{
                      ['--pct' as string]: `${calcPercent(clampedDockWidthPct, 18, 50)}%`,
                    }}
                    value={clampedDockWidthPct}
                    onChange={(e) => patchPreview({ dockWidthPercent: Number(e.target.value) })}
                    onPointerUp={commitPreview}
                    onKeyUp={commitPreview}
                  />
                  <div className="slider-ticks">
                    <span>18%</span>
                    <span>34%</span>
                    <span>50% 屏宽上限</span>
                  </div>
                </div>
              ) : (
                <div className="slider-row">
                  <div className="slider-label">
                    <span>窗口宽度（支持拖拽边缘调宽）</span>
                    <span className="slider-val-badge">
                      {clampedFloatingWidth}px · 上限 {maxWidthPx}px
                    </span>
                  </div>
                  <input
                    type="range"
                    min={260}
                    max={maxWidthPx}
                    step={4}
                    style={{
                      ['--pct' as string]: `${calcPercent(clampedFloatingWidth, 260, maxWidthPx)}%`,
                    }}
                    value={clampedFloatingWidth}
                    onChange={(e) => patchPreview({ floatingWidth: Number(e.target.value) })}
                    onPointerUp={commitPreview}
                    onKeyUp={commitPreview}
                  />
                  <div className="slider-ticks">
                    <span>260px</span>
                    <span>{Math.round((260 + maxWidthPx) / 2)}px</span>
                    <span>{maxWidthPx}px (50%)</span>
                  </div>
                </div>
              )}

              <div className={`slider-row ${config.layoutMode !== 'floating' ? 'is-disabled' : ''}`}>
                <div className="slider-label">
                  <span>窗口高度</span>
                  <span className="slider-val-badge">
                    {config.layoutMode === 'floating'
                      ? `${clampedFloatingHeight}px`
                      : windowMetrics.isTaskbarAutoHide
                        ? '自动全高（任务栏隐藏）'
                        : '自动适配任务栏'}
                  </span>
                </div>
                <input
                  type="range"
                  min={240}
                  max={maxHeightPx}
                  step={4}
                  disabled={config.layoutMode !== 'floating'}
                  style={{
                    ['--pct' as string]: `${
                      config.layoutMode === 'floating'
                        ? calcPercent(clampedFloatingHeight, 240, maxHeightPx)
                        : 100
                    }%`,
                  }}
                  value={config.layoutMode === 'floating' ? clampedFloatingHeight : maxHeightPx}
                  onChange={(e) => patchPreview({ floatingHeight: Number(e.target.value) })}
                  onPointerUp={commitPreview}
                  onKeyUp={commitPreview}
                />
                {config.layoutMode !== 'floating' && (
                  <div className="slider-disabled-hint">
                    停靠模式下高度自动适配任务栏（仅自由浮动模式可手动调节高度）
                  </div>
                )}
              </div>

              <div className="settings-rows">
                <div className="setting-row">
                  <div className="setting-meta">
                    <div className="setting-title">
                      <Pin size={13} />
                      <span>窗口置顶</span>
                    </div>
                    <div className="setting-desc">让主歌词窗口始终显示在其他应用上方</div>
                  </div>
                  <ToggleSwitch
                    checked={config.alwaysOnTop}
                    onChange={(next) => patch({ alwaysOnTop: next })}
                    ariaLabel="窗口置顶"
                  />
                </div>

                <div className="setting-row">
                  <div className="setting-meta">
                    <div className="setting-title">
                      <Lock size={13} />
                      <span>锁定鼠标穿透</span>
                    </div>
                    <div className="setting-desc">锁定后可通过系统托盘右键菜单解锁</div>
                  </div>
                  <ToggleSwitch
                    checked={config.clickThrough}
                    onChange={() => postToHost('toggle-click-through')}
                    ariaLabel="锁定鼠标穿透"
                  />
                </div>
              </div>
            </section>
          </>
        )}

        {activeCategory === 'lyrics' && (
          <>
            <section className="settings-card">
              <div className="settings-card-head">
                <h4>动效模式与延迟校准</h4>
                <span className="settings-card-sub">调校逐字滚动质感与歌曲歌词同步偏移</span>
              </div>

              <div className="segmented-grid cols-2">
                {ANIM_OPTIONS.map((opt) => (
                  <button
                    key={opt.id}
                    type="button"
                    className={`seg-btn stack left-align ${
                      config.animationMode === opt.id ? 'active' : ''
                    }`}
                    onClick={() => patch({ animationMode: opt.id })}
                  >
                    <span className="seg-title-row">
                      {opt.id === 'fluid' ? <Sparkles size={13} /> : <Zap size={13} />}
                      {opt.label}
                    </span>
                    <small>{opt.desc}</small>
                  </button>
                ))}
              </div>

              <div className="setting-row compact">
                <div className="setting-meta">
                  <div className="setting-title">渲染刷新率模式</div>
                  <div className="setting-desc">
                    60Hz 降低显卡占用；120Hz 释放高刷屏超细腻逐字扫光与弹簧滚动
                  </div>
                </div>
                <div className="mini-seg" role="group" aria-label="渲染刷新率模式">
                  <button
                    type="button"
                    data-fps-mode="60"
                    className={(config.frameRateMode ?? 60) === 60 ? 'active' : ''}
                    onClick={() => patch({ frameRateMode: 60 })}
                  >
                    60Hz
                  </button>
                  <button
                    type="button"
                    data-fps-mode="120"
                    className={config.frameRateMode === 120 ? 'active' : ''}
                    onClick={() => patch({ frameRateMode: 120 })}
                  >
                    120Hz
                  </button>
                </div>
              </div>

              <div className="slider-row">
                <div className="slider-label">
                  <span>全局延迟微调（默认 0ms 已校准）</span>
                  <span className="slider-val-badge">
                    {config.globalOffsetMs >= 0 ? `+${config.globalOffsetMs}` : config.globalOffsetMs}ms
                  </span>
                </div>
                <input
                  type="range"
                  min={-3000}
                  max={3000}
                  step={50}
                  style={{
                    ['--pct' as string]: `${calcPercent(config.globalOffsetMs, -3000, 3000)}%`,
                  }}
                  value={config.globalOffsetMs}
                  onChange={(e) => patchPreview({ globalOffsetMs: Number(e.target.value) })}
                  onPointerUp={commitPreview}
                  onKeyUp={commitPreview}
                />
              </div>

              {playback?.hasSession && playback.title && (
                <div className="slider-row">
                  <div className="slider-label">
                    <span className="ellipsis-label" title={playback.title}>
                      当前单曲专属偏移（{playback.title}）
                    </span>
                    <span className="slider-val-badge">
                      {currentSongOffset >= 0 ? `+${currentSongOffset}` : currentSongOffset}ms
                    </span>
                  </div>
                  <input
                    type="range"
                    min={-3000}
                    max={3000}
                    step={50}
                    style={{
                      ['--pct' as string]: `${calcPercent(currentSongOffset, -3000, 3000)}%`,
                    }}
                    value={currentSongOffset}
                    onChange={(e) =>
                      postToHost('set-song-offset', { offsetMs: Number(e.target.value) })
                    }
                  />
                </div>
              )}
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>本地自动延迟识别</h4>
                <span className="settings-card-sub">基于本机回环音频人声包络与歌词区间比对</span>
              </div>

              <div className="setting-row">
                <div className="setting-meta">
                  <div className="setting-title">
                    <Activity size={13} />
                    <span>自动识别歌词与歌曲延迟</span>
                  </div>
                  <div className="setting-desc">
                    {autoCalStatus?.message || '切歌后自动估算并记住当前歌曲偏移，全程纯本地运算。'}
                  </div>
                </div>
                <ToggleSwitch
                  checked={config.autoCalibrateLatency !== false}
                  onChange={(next) => patch({ autoCalibrateLatency: next })}
                  ariaLabel="本地自动识别歌词与歌曲延迟"
                />
              </div>

              <div className="btn-row">
                <button
                  type="button"
                  className="mini-action primary"
                  onClick={() => postToHost('run-auto-calibration')}
                >
                  <Activity size={13} /> 立即校准当前歌曲
                </button>
              </div>

              {canShowFeedback && (
                <div className="delay-feedback-block">
                  <div className="feedback-prompt">
                    校准结果体验如何？点击可即时微调并供跨曲目自适应学习：
                  </div>
                  <div className="feedback-row">
                    <button
                      type="button"
                      className={`feedback-btn ${
                        autoCalStatus?.feedbackState === 'faster' ? 'active-warn' : ''
                      }`}
                      onClick={() => postToHost('delay-feedback', { action: 'faster' })}
                      title="歌词提前出现：立即向负方向步进 -150ms，可连点微调"
                    >
                      <Rewind size={13} /> 偏快了
                    </button>
                    <button
                      type="button"
                      className={`feedback-btn ${
                        autoCalStatus?.feedbackState === 'accurate' ? 'active-good' : ''
                      }`}
                      onClick={() => postToHost('delay-feedback', { action: 'accurate' })}
                      title="锁定当前单曲偏移为高置信度已验证值"
                    >
                      <Check size={13} /> 很准确
                    </button>
                    <button
                      type="button"
                      className={`feedback-btn ${
                        autoCalStatus?.feedbackState === 'slower' ? 'active-warn' : ''
                      }`}
                      onClick={() => postToHost('delay-feedback', { action: 'slower' })}
                      title="歌词滞后出现：立即向正方向步进 +150ms，可连点微调"
                    >
                      <FastForward size={13} /> 偏慢了
                    </button>
                  </div>
                  {(autoCalStatus?.feedbackMessage || (autoCalStatus?.learnedSamples ?? 0) > 0) && (
                    <div className="feedback-meta">
                      {autoCalStatus?.feedbackMessage
                        ? autoCalStatus.feedbackMessage
                        : `自适应模型已学习 ${autoCalStatus?.learnedSamples} 次（当前音源+设备修正 ${
                            (autoCalStatus?.learnedBiasMs ?? 0) >= 0 ? '+' : ''
                          }${autoCalStatus?.learnedBiasMs ?? 0}ms）`}
                    </div>
                  )}
                </div>
              )}
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>歌词排版与动效细节</h4>
                <span className="settings-card-sub">控制主歌词字号、对齐方向及流体细节</span>
              </div>

              <div className="slider-row">
                <div className="slider-label">
                  <span>主歌词字号</span>
                  <span className="slider-val-badge">{config.fontSize}px</span>
                </div>
                <input
                  type="range"
                  min={16}
                  max={40}
                  style={{
                    ['--pct' as string]: `${calcPercent(config.fontSize, 16, 40)}%`,
                  }}
                  value={config.fontSize}
                  onChange={(e) => patchPreview({ fontSize: Number(e.target.value) })}
                  onPointerUp={commitPreview}
                  onKeyUp={commitPreview}
                />
              </div>

              <div className="setting-row compact">
                <span className="setting-title">对齐方式（自动/镜像保留双声部错位）</span>
                <div className="mini-seg" role="group" aria-label="对齐方式">
                  <button
                    type="button"
                    data-align-mode="auto"
                    className={config.textAlign === 'auto' ? 'active' : ''}
                    onClick={() => patch({ textAlign: 'auto' })}
                    title="左半屏主左副右，右半屏主右副左"
                  >
                    自动
                  </button>
                  <button
                    type="button"
                    data-align-mode="mirror"
                    className={config.textAlign === 'mirror' ? 'active' : ''}
                    onClick={() => patch({ textAlign: 'mirror' })}
                    title="保留双声部左右错位，但左右方向与自动相反"
                  >
                    镜像
                  </button>
                  <button
                    type="button"
                    data-align-mode="left"
                    className={config.textAlign === 'left' ? 'active' : ''}
                    onClick={() => patch({ textAlign: 'left' })}
                  >
                    左
                  </button>
                  <button
                    type="button"
                    data-align-mode="center"
                    className={config.textAlign === 'center' ? 'active' : ''}
                    onClick={() => patch({ textAlign: 'center' })}
                  >
                    中
                  </button>
                  <button
                    type="button"
                    data-align-mode="right"
                    className={config.textAlign === 'right' ? 'active' : ''}
                    onClick={() => patch({ textAlign: 'right' })}
                  >
                    右
                  </button>
                </div>
              </div>

              {config.animationMode === 'fluid' && (
                <div className="settings-rows">
                  <div className="setting-row compact">
                    <div className="setting-meta">
                      <div className="setting-title">非当前行景深模糊</div>
                      <div className="setting-desc">让上下未播放行产生柔和的景深层次感</div>
                    </div>
                    <ToggleSwitch
                      checked={config.enableBlurDepth}
                      onChange={(next) => patch({ enableBlurDepth: next })}
                      ariaLabel="非当前行景深模糊"
                    />
                  </div>

                  <div className="setting-row compact">
                    <div className="setting-meta">
                      <div className="setting-title">弹簧阻尼物理滚动</div>
                      <div className="setting-desc">切行时采用弹性缓动平滑过渡</div>
                    </div>
                    <ToggleSwitch
                      checked={config.enableSpring}
                      onChange={(next) => patch({ enableSpring: next })}
                      ariaLabel="弹簧阻尼物理滚动"
                    />
                  </div>
                </div>
              )}
            </section>
          </>
        )}

        {activeCategory === 'sources' && (
          <>
            <section className="settings-card">
              <div className="settings-card-head">
                <h4>Apple Music 官方歌词直连</h4>
                <span className={`token-status ${config.hasAppleMusicToken ? 'connected' : ''}`}>
                  {config.hasAppleMusicToken ? `已登录 · ${storefrontLabel}` : '未登录（多源兜底中）'}
                </span>
              </div>

              <div className="token-desc">
                登录一次即可自动同步商店区并直连官方逐字 / 译文歌词，支持歌名清洗、跨区回退与自动降级。
              </div>

              <div className="btn-row">
                <button
                  type="button"
                  className="mini-action primary"
                  onClick={() => postToHost('open-apple-login')}
                >
                  <LogIn size={13} /> 登录 Apple Music 账号
                </button>
                {config.hasAppleMusicToken && (
                  <>
                    <button
                      type="button"
                      className="mini-action"
                      onClick={() => postToHost('verify-apple-token')}
                    >
                      <CheckCircle2 size={13} /> 检测授权
                    </button>
                    <button
                      type="button"
                      className="mini-action danger-ghost"
                      onClick={() => postToHost('clear-apple-token')}
                    >
                      <Unlink size={13} /> 退出登录
                    </button>
                  </>
                )}
                <button
                  type="button"
                  className="mini-action"
                  onClick={() => setShowManualToken((v) => !v)}
                >
                  {showManualToken ? '收起手动输入' : '手动粘贴凭证'}
                </button>
              </div>

              {showManualToken && (
                <div className="manual-token-row">
                  <input
                    type="password"
                    placeholder="粘贴 music.apple.com 中的 media-user-token"
                    value={manualTokenInput}
                    onChange={(e) => setManualTokenInput(e.target.value)}
                  />
                  <button
                    type="button"
                    className="mini-action primary"
                    onClick={handleSaveManualToken}
                  >
                    保存并验证
                  </button>
                </div>
              )}
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>歌词检索与兜底</h4>
                <span className="settings-card-sub">配置默认优先音源、在线补充与离线日语罗马音</span>
              </div>

              <div className="source-selector-block">
                <div className="setting-meta">
                  <div className="setting-title">默认歌词来源</div>
                  <div className="setting-desc">
                    默认按「AMLL 逐字 → Apple 官方 → 网易云 / QQ / LRCLIB → 自定义源」顺位检索，可自选首推源（切换后立即重拉当前歌曲）
                  </div>
                </div>
                <div className="source-pill-grid" data-testid="default-source-grid">
                  {allSourceOptions.map((opt) => (
                    <button
                      key={opt.id}
                      type="button"
                      data-source-id={opt.id}
                      className={`seg-btn ${(config.defaultLyricsSource || 'amll-db') === opt.id ? 'active' : ''}`}
                      onClick={() => patch({ defaultLyricsSource: opt.id })}
                    >
                      {opt.label}
                    </button>
                  ))}
                </div>
              </div>

              <div className="custom-sources-block">
                <div className="custom-sources-head">
                  <div className="setting-meta">
                    <div className="setting-title">
                      <Globe size={13} />
                      <span>自定义歌词来源</span>
                    </div>
                    <div className="setting-desc">
                      支持 URL 模板（{'{title}'} / {'{artist}'} / {'{album}'} / {'{duration}'} / {'{catalogId}'}）、自定义请求头与 TTML / LRC / JSON 映射
                    </div>
                  </div>
                  <button
                    type="button"
                    className="mini-action primary"
                    data-action="add-custom-source"
                    onClick={openAddCustomSource}
                  >
                    <Plus size={13} /> 添加自定义来源
                  </button>
                </div>

                {customSources.length === 0 ? (
                  <div className="custom-sources-empty">
                    尚未添加自定义歌词源。添加后可启用、排序并设为默认歌词来源。
                  </div>
                ) : (
                  <div className="custom-sources-list">
                    {customSources.map((src, idx) => (
                      <div key={src.id} className={`custom-source-item ${src.enabled ? '' : 'is-disabled'}`}>
                        <div className="custom-source-info">
                          <div className="custom-source-name-row">
                            <span className="custom-source-name">{src.name}</span>
                            <span className="custom-source-badge">{(src.format || 'auto').toUpperCase()}</span>
                          </div>
                          <div className="custom-source-url" title={src.urlTemplate}>
                            {src.urlTemplate}
                          </div>
                        </div>
                        <div className="custom-source-actions">
                          <ToggleSwitch
                            checked={src.enabled !== false}
                            onChange={(next) => {
                              const updated = customSources.map((item) =>
                                item.id === src.id ? { ...item, enabled: next } : item
                              );
                              commitCustomSources(updated);
                            }}
                            ariaLabel={`启用 ${src.name}`}
                          />
                          <button
                            type="button"
                            className="icon-mini-btn"
                            disabled={idx === 0}
                            title="上移优先级"
                            onClick={() => handleMoveCustomSource(idx, -1)}
                          >
                            <ArrowUp size={12} />
                          </button>
                          <button
                            type="button"
                            className="icon-mini-btn"
                            disabled={idx === customSources.length - 1}
                            title="下移优先级"
                            onClick={() => handleMoveCustomSource(idx, 1)}
                          >
                            <ArrowDown size={12} />
                          </button>
                          <button
                            type="button"
                            className="icon-mini-btn"
                            title="编辑"
                            onClick={() => openEditCustomSource(src)}
                          >
                            <Pencil size={12} />
                          </button>
                          <button
                            type="button"
                            className="icon-mini-btn is-danger"
                            title="删除"
                            onClick={() => handleDeleteCustomSource(src.id, src.name)}
                          >
                            <Trash2 size={12} />
                          </button>
                        </div>
                      </div>
                    ))}
                  </div>
                )}
              </div>

              <div className="settings-rows">
                <div className="setting-row">
                  <div className="setting-meta">
                    <div className="setting-title">切歌自动并发检索</div>
                    <div className="setting-desc">未命中官方直连时并发检索 AMLL / 网易云 / QQ / LRCLIB</div>
                  </div>
                  <ToggleSwitch
                    checked={config.enableOnlineComplement}
                    onChange={(next) => patch({ enableOnlineComplement: next })}
                    ariaLabel="切歌自动并发检索"
                  />
                </div>

                <div className="setting-row">
                  <div className="setting-meta">
                    <div className="setting-title">日语歌曲本地罗马音兜底</div>
                    <div className="setting-desc">离线解析假名并生成罗马音标注，无需外网词典</div>
                  </div>
                  <ToggleSwitch
                    checked={config.autoRomajiFallback}
                    onChange={(next) => patch({ autoRomajiFallback: next })}
                    ariaLabel="日语歌曲本地罗马音兜底"
                  />
                </div>
              </div>
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>系统启动</h4>
                <span className="settings-card-sub">随系统登录自动启动</span>
              </div>

              <div className="setting-row">
                <div className="setting-meta">
                  <div className="setting-title">Windows 开机自动启动</div>
                  <div className="setting-desc">登录 Windows 后自动在后台启动桌面歌词</div>
                </div>
                <ToggleSwitch
                  checked={config.autoStart}
                  onChange={(next) => patch({ autoStart: next })}
                  ariaLabel="Windows 开机自动启动"
                />
              </div>
            </section>
          </>
        )}

        {activeCategory === 'maintenance' && (
          <>
            <section className="settings-card">
              <div className="settings-card-head">
                <h4>配置备份与本地缓存</h4>
                <span className="settings-card-sub">导出配置或清理本地歌词检索数据</span>
              </div>

              <div className="maintenance-row">
                <div className="maint-meta">
                  <span className="setting-title">配置自动滚动备份</span>
                  <small>
                    已保留 {cacheStats.backupCount} / 5 份快照（含延迟学习模型），损坏时自动恢复
                  </small>
                </div>
                <div className="btn-row">
                  <button
                    type="button"
                    className="mini-action"
                    onClick={() => postToHost('export-config')}
                  >
                    <Download size={13} /> 导出
                  </button>
                  <button
                    type="button"
                    className="mini-action"
                    onClick={() => postToHost('import-config')}
                  >
                    <Upload size={13} /> 导入
                  </button>
                </div>
              </div>

              <div className="maintenance-row">
                <div className="maint-meta">
                  <span className="setting-title">本地歌词与检索缓存</span>
                  <small>当前占用 {formatBytes(cacheStats.cacheBytes)}，清理时保留配置与授权</small>
                </div>
                <button
                  type="button"
                  className="mini-action"
                  onClick={() => setConfirmMode('clear-cache')}
                >
                  <Trash2 size={13} /> 清除缓存
                </button>
              </div>

              <div className="maintenance-row">
                <div className="maint-meta">
                  <span className="setting-title">运行与崩溃日志</span>
                  <small>遇到异常时可一键打开脱敏日志目录，不含个人登录凭证</small>
                </div>
                <button
                  type="button"
                  className="mini-action"
                  data-action="open-logs-folder"
                  onClick={() => postToHost('open-logs-folder')}
                >
                  <FolderOpen size={13} /> 打开日志文件夹
                </button>
              </div>
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>重置与恢复</h4>
                <span className="settings-card-sub">恢复全部设置至出厂默认值</span>
              </div>
              <div className="maintenance-row">
                <div className="maint-meta">
                  <span className="setting-title">重置所有设置</span>
                  <small>操作前自动备份当前配置，随后重置全部参数与延迟学习记录</small>
                </div>
                <button
                  type="button"
                  className="mini-action"
                  onClick={() => setConfirmMode('reset-all')}
                >
                  <RotateCcw size={13} /> 重置所有设置
                </button>
              </div>
            </section>
          </>
        )}

        {activeCategory === 'about' && (
          <>
            {/* Card 1: Brand, Dynamic Version & Auto-Update */}
            <section className="settings-card">
              <div className="about-brand-row">
                <div className="about-brand-left">
                  <img
                    className="about-app-icon"
                    src="./logo-full.png"
                    alt="Apple Music 桌面歌词"
                    draggable={false}
                  />
                  <div className="about-brand-meta">
                    <div className="about-brand-title-line">
                      <h4>Apple Music 桌面歌词</h4>
                      <span className="about-version-pill" data-testid="app-version-pill">
                        v{appMeta.version || updateState.currentVersion || '1.6.1'}
                      </span>
                    </div>
                    <span className="settings-card-sub">
                      轻量级 Windows 11 原生双声部逐字桌面歌词提取与展示器
                    </span>
                  </div>
                </div>

                <div className="btn-row">
                  <button
                    type="button"
                    className="mini-action"
                    data-action="open-changelog"
                    onClick={() => setChangelogOpen(true)}
                  >
                    <FileText size={13} /> 更新内容
                  </button>
                  <button
                    type="button"
                    className="mini-action"
                    data-about-link="github"
                    onClick={() =>
                      openExternal(
                        appMeta.repoUrl || 'https://github.com/SANAE518/apple-music-desktop-lyrics'
                      )
                    }
                  >
                    <ExternalLink size={13} /> 项目主页 (GitHub)
                  </button>
                  <button
                    type="button"
                    className="mini-action primary"
                    data-action="check-updates"
                    disabled={
                      updateState.status === 'checking' ||
                      updateState.status === 'downloading' ||
                      updateState.status === 'installing'
                    }
                    onClick={() => postToHost('check-updates')}
                  >
                    <RefreshCw
                      size={13}
                      className={updateState.status === 'checking' ? 'spin-icon' : ''}
                    />{' '}
                    {updateState.status === 'checking' ? '检查中…' : '检查更新'}
                  </button>
                </div>
              </div>

              <div className="settings-rows">
                <div className="setting-row compact">
                  <div className="setting-meta">
                    <div className="setting-title">启动时自动检查更新</div>
                    <div className="setting-desc">
                      进入主界面稳定后后台静默检测 GitHub Releases 新版本，断网时静默忽略
                    </div>
                  </div>
                  <ToggleSwitch
                    checked={config.autoCheckUpdates !== false}
                    onChange={(next) => patch({ autoCheckUpdates: next })}
                    ariaLabel="启动时自动检查更新"
                  />
                </div>
              </div>

              {updateState.status !== 'idle' && (
                <div className={`about-update-box status-${updateState.status}`}>
                  <div className="about-update-head">
                    <span className="about-update-msg">{updateState.message}</span>
                    {updateState.status === 'available' && (
                      <div className="btn-row">
                        <button
                          type="button"
                          className="mini-action primary"
                          onClick={() => postToHost('install-update')}
                        >
                          <Download size={13} /> 立即更新
                        </button>
                        {updateState.releasePageUrl && (
                          <button
                            type="button"
                            className="mini-action"
                            onClick={() => openExternal(updateState.releasePageUrl!)}
                          >
                            前往下载页
                          </button>
                        )}
                      </div>
                    )}
                  </div>

                  {updateState.releaseNotes && updateState.status === 'available' && (
                    <div className="about-update-notes">{updateState.releaseNotes}</div>
                  )}

                  {(updateState.status === 'downloading' ||
                    updateState.status === 'installing') && (
                    <div className="about-progress-wrap">
                      <div className="about-progress-track">
                        <div
                          className="about-progress-fill"
                          style={{ width: `${Math.max(2, updateState.progressPercent)}%` }}
                        />
                      </div>
                      <span className="about-progress-pct">{updateState.progressPercent}%</span>
                    </div>
                  )}
                </div>
              )}
            </section>

            {/* Card 2: Author & Contact Info with Compact 40x40 Circular Avatar (Fig 13) */}
            <section className="settings-card">
              <div className="about-author-head">
                <div className="about-author-avatar-wrap">
                  <button
                    type="button"
                    className={`about-author-avatar-btn ${authorBubbleVisible ? 'is-speaking' : ''}`}
                    data-action="author-avatar-voice"
                    aria-label="作者头像"
                    onClick={handleAuthorAvatarClick}
                  >
                    <img
                      className="about-author-avatar"
                      src={authorAvatar}
                      alt="作者头像"
                      draggable={false}
                    />
                  </button>
                  <div
                    className={`about-author-bubble ${authorBubbleVisible ? 'is-visible' : ''}`}
                    data-testid="author-voice-bubble"
                    role="status"
                    aria-live="polite"
                    aria-hidden={!authorBubbleVisible}
                  >
                    おっす~
                  </div>
                </div>
                <div className="about-author-meta">
                  <h4>作者与联系方式</h4>
                  <span className="settings-card-sub">
                    欢迎反馈 Bug、提出建议或联系侵权处理
                  </span>
                </div>
              </div>

              <div className="about-contact-list">
                <div className="about-contact-row">
                  <span className="about-contact-label">作者推特 (X)</span>
                  <div className="about-contact-values">
                    <button
                      type="button"
                      className="about-link-chip"
                      onClick={() => openExternal('https://x.com/th_KochiyaSanae')}
                    >
                      @th_KochiyaSanae <ExternalLink size={11} />
                    </button>
                    <button
                      type="button"
                      className="about-link-chip"
                      onClick={() => openExternal('https://x.com/SANAE518_')}
                    >
                      @SANAE518_ <ExternalLink size={11} />
                    </button>
                  </div>
                </div>

                <div className="about-contact-row">
                  <span className="about-contact-label">作者 QQ</span>
                  <div className="about-contact-values">
                    <span className="about-mono-val">1981025731</span>
                    <button
                      type="button"
                      className="about-copy-btn"
                      data-copy="qq"
                      onClick={() => handleCopyText('qq', '1981025731', ' QQ 号')}
                    >
                      {copiedKey === 'qq' ? <Check size={11} /> : <Copy size={11} />}
                      {copiedKey === 'qq' ? '已复制' : '复制'}
                    </button>
                  </div>
                </div>

                <div className="about-contact-row is-emails">
                  <span className="about-contact-label">作者邮箱</span>
                  <div className="about-email-list">
                    {[
                      '2896768805xu@gmail.com',
                      'sanae518@foxmail.com',
                      '1981025731@qq.com',
                    ].map((email) => (
                      <div key={email} className="about-email-item">
                        <button
                          type="button"
                          className="about-email-link"
                          onClick={() => openExternal(`mailto:${email}`)}
                          title={`发送邮件至 ${email}`}
                        >
                          <Mail size={12} />
                          <span>{email}</span>
                        </button>
                        <button
                          type="button"
                          className="about-copy-btn"
                          data-copy={email}
                          onClick={() => handleCopyText(email, email, '邮箱')}
                        >
                          {copiedKey === email ? <Check size={11} /> : <Copy size={11} />}
                          {copiedKey === email ? '已复制' : '复制'}
                        </button>
                      </div>
                    ))}
                  </div>
                </div>
              </div>
            </section>

            {/* Card 3: Open Source License & Acknowledgements */}
            <section className="settings-card">
              <div className="settings-card-head">
                <h4>开源协议与致谢</h4>
                <span className="settings-card-sub">
                  仅合规引用 MIT / Apache-2.0 / CC0 许可依赖
                </span>
              </div>
              <p className="about-license-lead">
                本项目采用{' '}
                <button
                  type="button"
                  className="about-inline-link"
                  onClick={() =>
                    openExternal(
                      'https://github.com/SANAE518/apple-music-desktop-lyrics/blob/main/LICENSE'
                    )
                  }
                >
                  MIT License <ExternalLink size={11} />
                </button>{' '}
                开源发布，感谢以下优秀开源项目与社区参考：
              </p>
              <ul className="about-ack-list">
                <li className="about-ack-item">
                  <div className="about-ack-links">
                    <button
                      type="button"
                      className="about-inline-link"
                      onClick={() =>
                        openExternal('https://github.com/amll-dev/applemusic-like-lyrics')
                      }
                    >
                      amll-dev/applemusic-like-lyrics <ExternalLink size={11} />
                    </button>
                  </div>
                  <span className="about-ack-desc">
                    Apple Music 风格逐字歌词渲染与弹簧排版核心
                  </span>
                </li>
                <li className="about-ack-item">
                  <div className="about-ack-links">
                    <button
                      type="button"
                      className="about-inline-link"
                      onClick={() => openExternal('https://github.com/amll-dev/amll-ttml-db')}
                    >
                      amll-dev/amll-ttml-db <ExternalLink size={11} />
                    </button>
                  </div>
                  <span className="about-ack-desc">
                    社区维护的高质量 TTML 逐字歌词、译文与音译库 (CC0 1.0)
                  </span>
                </li>
                <li className="about-ack-item">
                  <div className="about-ack-links">
                    <button
                      type="button"
                      className="about-inline-link"
                      onClick={() => openExternal('https://github.com/hexenq/kuroshiro')}
                    >
                      kuroshiro <ExternalLink size={11} />
                    </button>
                    <span className="about-ack-sep">&amp;</span>
                    <button
                      type="button"
                      className="about-inline-link"
                      onClick={() => openExternal('https://github.com/takuyaa/kuromoji.js')}
                    >
                      kuromoji.js <ExternalLink size={11} />
                    </button>
                  </div>
                  <span className="about-ack-desc">
                    离线日语假名与 Hepburn 罗马音注音引擎
                  </span>
                </li>
                <li className="about-ack-item">
                  <div className="about-ack-links">
                    <button
                      type="button"
                      className="about-inline-link"
                      onClick={() =>
                        openExternal('https://github.com/ElliottZhao666666/AM-Desktop-Lyrics')
                      }
                    >
                      ElliottZhao666666/AM-Desktop-Lyrics <ExternalLink size={11} />
                    </button>
                  </div>
                  <span className="about-ack-desc">
                    Windows 版 Apple Music 歌词接口与 SMTC 同步方案参考
                  </span>
                </li>
                <li className="about-ack-item">
                  <div className="about-ack-links">
                    <button
                      type="button"
                      className="about-inline-link"
                      onClick={() =>
                        openExternal('https://github.com/WXRIW/Lyricify-Lyrics-Helper')
                      }
                    >
                      WXRIW/Lyricify-Lyrics-Helper <ExternalLink size={11} />
                    </button>
                  </div>
                  <span className="about-ack-desc">
                    多平台歌词检索与译文合并思路参考
                  </span>
                </li>
              </ul>
            </section>

            {/* Card 4: Disclaimer (strictly verbatim per v1.5 Section 2.5.1) */}
            <section className="settings-card">
              <div className="settings-card-head">
                <h4>免责申明</h4>
              </div>
              <p className="about-disclaimer-text">
                在我用 apple music 之后我就很想搞个桌面歌词，然后我去 b站找了一圈发现要么就是做的有点烂要么就是没人做（）md 自己搞一个算了。结果发现 ai太好用了（喜）如果有啥侵权的或者啥别的可能有问题的东西请一定第一时间联系我。呃呃我应该会尽快看到然后加班的（）
              </p>
            </section>
          </>
        )}
      </div>

      {/* v1.6 New #1: Changelog / What's New Modal */}
      {changelogOpen && (
        <div
          className="confirm-overlay"
          onMouseDown={(e) => e.target === e.currentTarget && setChangelogOpen(false)}
        >
          <div className="confirm-card settings-dialog-card changelog-modal-card" role="dialog" aria-label="更新内容">
            <div className="changelog-modal-head">
              <div className="confirm-title">
                <FileText size={16} /> 更新内容（当前 v{appMeta.version || '1.6.1'}）
              </div>
              <button
                type="button"
                className="crash-modal-close"
                aria-label="关闭"
                onClick={() => setChangelogOpen(false)}
              >
                <X size={15} />
              </button>
            </div>

            <div className="changelog-modal-body">
              {updateState.status === 'available' && updateState.latestVersion && updateState.releaseNotes && (
                <div className="changelog-online-banner">
                  <div className="changelog-online-title">
                    GitHub 最新版本 v{updateState.latestVersion} 发布说明
                  </div>
                  <div className="changelog-online-notes">{updateState.releaseNotes}</div>
                </div>
              )}

              {changelogEntries.length > 0 ? (
                changelogEntries.map((entry) => (
                  <div key={entry.title} className="changelog-version-block">
                    <h5 className="changelog-version-title">{entry.title}</h5>
                    {entry.summary && <p className="changelog-version-summary">{entry.summary}</p>}
                    {entry.groups.map((grp, gIdx) => (
                      <div key={grp.heading || `g-${gIdx}`} className="changelog-group">
                        {grp.heading && <div className="changelog-group-title">{grp.heading}</div>}
                        <ul className="changelog-list">
                          {grp.items.map((item, idx) => (
                            <li key={idx}>{renderInlineMarkdown(item)}</li>
                          ))}
                        </ul>
                      </div>
                    ))}
                  </div>
                ))
              ) : (
                <p className="confirm-text">
                  暂无本地更新日志，可点击下方按钮前往 GitHub 查看完整发布说明。
                </p>
              )}
            </div>

            <div className="confirm-actions changelog-modal-actions">
              <button
                type="button"
                className="mini-action"
                data-action="open-github-releases"
                onClick={() =>
                  openExternal(
                    `${appMeta.repoUrl || 'https://github.com/SANAE518/apple-music-desktop-lyrics'}/releases`
                  )
                }
              >
                <ExternalLink size={13} /> 在 GitHub 查看完整发布页
              </button>
              <button
                type="button"
                className="mini-action"
                data-action="open-detailed-changelog"
                onClick={() => postToHost('open-detailed-changelog')}
              >
                <FileText size={13} /> 查看详细更新内容
              </button>
              <button
                type="button"
                className="mini-action primary"
                onClick={() => setChangelogOpen(false)}
              >
                关闭
              </button>
            </div>
          </div>
        </div>
      )}

      {/* Custom Lyrics Source Add / Edit Modal (v1.6.1 Req #2) */}
      {customSourceDraft && (
        <div
          className="confirm-overlay"
          onMouseDown={(e) => e.target === e.currentTarget && setCustomSourceDraft(null)}
        >
          <div className="confirm-card settings-dialog-card custom-source-modal" role="dialog" aria-label="自定义歌词来源">
            <div className="changelog-modal-head">
              <div className="confirm-title">
                <Globe size={16} /> {customSourceDraft.id ? '编辑自定义歌词来源' : '添加自定义歌词来源'}
              </div>
              <button
                type="button"
                className="crash-modal-close"
                aria-label="关闭"
                onClick={() => setCustomSourceDraft(null)}
              >
                <X size={15} />
              </button>
            </div>

            <div className="custom-source-form">
              <label className="cs-field">
                <span>来源名称 *</span>
                <input
                  type="text"
                  placeholder="例如：自建 TTML 镜像 / 个人歌词 API"
                  value={customSourceDraft.name}
                  onChange={(e) =>
                    setCustomSourceDraft({ ...customSourceDraft, name: e.target.value })
                  }
                />
              </label>

              <label className="cs-field">
                <span>请求 URL 模板 *</span>
                <input
                  type="text"
                  placeholder="https://example.com/api/lyrics?title={title}&artist={artist}&duration={duration}"
                  value={customSourceDraft.urlTemplate}
                  onChange={(e) =>
                    setCustomSourceDraft({ ...customSourceDraft, urlTemplate: e.target.value })
                  }
                />
                <small>
                  可用占位符：{'{title}'}、{'{artist}'}、{'{album}'}、{'{duration}'}（秒）、{'{durationMs}'}、{'{catalogId}'}
                </small>
              </label>

              <div className="cs-field">
                <span>响应解析格式</span>
                <div className="segmented-grid cols-4">
                  {(['auto', 'ttml', 'lrc', 'json'] as const).map((fmt) => (
                    <button
                      key={fmt}
                      type="button"
                      className={`seg-btn ${customSourceDraft.format === fmt ? 'active' : ''}`}
                      onClick={() => setCustomSourceDraft({ ...customSourceDraft, format: fmt })}
                    >
                      {fmt === 'auto' ? '自动识别' : fmt.toUpperCase()}
                    </button>
                  ))}
                </div>
              </div>

              {(customSourceDraft.format === 'json' || customSourceDraft.format === 'auto') && (
                <div className="cs-json-grid">
                  <label className="cs-field">
                    <span>JSON 歌词字段路径（可选）</span>
                    <input
                      type="text"
                      placeholder="如 data.lyric 或 lrc.lyric"
                      value={customSourceDraft.jsonLyricPath}
                      onChange={(e) =>
                        setCustomSourceDraft({ ...customSourceDraft, jsonLyricPath: e.target.value })
                      }
                    />
                  </label>
                  <label className="cs-field">
                    <span>JSON 译文字段路径（可选）</span>
                    <input
                      type="text"
                      placeholder="如 data.translation"
                      value={customSourceDraft.jsonTranslationPath}
                      onChange={(e) =>
                        setCustomSourceDraft({
                          ...customSourceDraft,
                          jsonTranslationPath: e.target.value,
                        })
                      }
                    />
                  </label>
                  <label className="cs-field">
                    <span>JSON 音译字段路径（可选）</span>
                    <input
                      type="text"
                      placeholder="如 data.romaji"
                      value={customSourceDraft.jsonRomajiPath}
                      onChange={(e) =>
                        setCustomSourceDraft({ ...customSourceDraft, jsonRomajiPath: e.target.value })
                      }
                    />
                  </label>
                </div>
              )}

              <label className="cs-field">
                <span>自定义请求头（可选，每行一条 Key: Value）</span>
                <textarea
                  rows={2}
                  placeholder={'Authorization: Bearer your-token\nX-Api-Key: 123456'}
                  value={customSourceDraft.headersText}
                  onChange={(e) =>
                    setCustomSourceDraft({ ...customSourceDraft, headersText: e.target.value })
                  }
                />
              </label>

              {customSourceError && <div className="cs-error">{customSourceError}</div>}
            </div>

            <div className="confirm-actions">
              <button
                type="button"
                className="mini-action"
                onClick={() => setCustomSourceDraft(null)}
              >
                取消
              </button>
              <button
                type="button"
                className="mini-action primary"
                data-action="save-custom-source"
                onClick={handleSaveCustomSource}
              >
                保存来源
              </button>
            </div>
          </div>
        </div>
      )}

      {/* Secondary Confirmation Dialogs */}
      {confirmMode === 'clear-cache' && (
        <div
          className="confirm-overlay"
          onMouseDown={(e) => e.target === e.currentTarget && setConfirmMode('none')}
        >
          <div className="confirm-card settings-dialog-card">
            <div className="confirm-title">
              <Trash2 size={16} /> 确认清除本地缓存？
            </div>
            <p className="confirm-text">
              将清理已缓存的歌词文件、检索映射与临时罗马音缓存（当前{' '}
              {formatBytes(cacheStats.cacheBytes)}）。窗口设置、自定义色槽与 Apple Music 登录授权不受影响，清理后会为当前歌曲重新获取歌词。
            </p>
            <div className="setting-row compact confirm-toggle-row">
              <span>同时重置单曲手动匹配与单曲延迟偏移记录</span>
              <ToggleSwitch
                checked={resetTrackRecords}
                onChange={setResetTrackRecords}
                ariaLabel="同时重置单曲手动匹配与单曲延迟偏移记录"
              />
            </div>
            <div className="confirm-actions">
              <button
                type="button"
                className="mini-action"
                onClick={() => setConfirmMode('none')}
              >
                取消
              </button>
              <button
                type="button"
                className="mini-action primary"
                onClick={handleConfirmClearCache}
              >
                确认清除
              </button>
            </div>
          </div>
        </div>
      )}

      {confirmMode === 'reset-all' && (
        <div
          className="confirm-overlay"
          onMouseDown={(e) => e.target === e.currentTarget && setConfirmMode('none')}
        >
          <div className="confirm-card settings-dialog-card">
            <div className="confirm-title">
              <AlertTriangle size={16} /> 确认重置所有设置？
            </div>
            <p className="confirm-text">
              操作前会自动备份一份当前配置快照。确认后将恢复窗口布局、背景材质与色槽、动效模式、延迟偏移与学习记录等全部设置至出厂默认状态。
            </p>
            <div className="confirm-actions">
              <button
                type="button"
                className="mini-action"
                onClick={() => setConfirmMode('none')}
              >
                取消
              </button>
              <button
                type="button"
                className="mini-action primary"
                onClick={handleConfirmResetAll}
              >
                确认重置
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  );
};
