import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Move } from 'lucide-react';
import {
  argbHexToRgba,
  DEFAULT_CONFIG,
  getEffectiveArgb,
  type AppConfig,
  type AutoCalibrationStatus,
  type CacheStats,
  type LyricDocumentDto,
  type LyricSearchCandidate,
  type PlaybackSnapshot,
} from './types';
import { postToHost, subscribeHostMessages } from './bridge';
import { enrichDocumentWithRomaji, warmupKuroshiro } from './services/romajiService';
import { LiquidGlassDefs } from './components/LiquidGlassDefs';
import { ErrorBoundary } from './components/ErrorBoundary';
import { LyricsStage } from './components/LyricsStage';
import { TopBar } from './components/TopBar';
import { QuickControls } from './components/QuickControls';
import { SettingsPanel } from './components/SettingsPanel';
import { SearchModal } from './components/SearchModal';

const RESIZE_EDGES = ['n', 's', 'w', 'e', 'nw', 'ne', 'sw', 'se'] as const;

export const App: React.FC = () => {
  const [config, setConfig] = useState<AppConfig>(DEFAULT_CONFIG);
  const [playback, setPlayback] = useState<PlaybackSnapshot | null>(null);
  const [rawLyrics, setRawLyrics] = useState<LyricDocumentDto | null>(null);
  const [lyrics, setLyrics] = useState<LyricDocumentDto | null>(null);
  const [cacheStats, setCacheStats] = useState<CacheStats>({ cacheBytes: 0, backupCount: 0 });
  const [autoCalStatus, setAutoCalStatus] = useState<AutoCalibrationStatus | null>(null);

  const [hovered, setHovered] = useState(false);
  const [dragMode, setDragMode] = useState(false);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [searchOpen, setSearchOpen] = useState(false);
  const [searchCandidates, setSearchCandidates] = useState<LyricSearchCandidate[]>([]);
  const [searching, setSearching] = useState(false);
  const [toastMsg, setToastMsg] = useState<string | null>(null);

  const activeSearchReqRef = useRef('');
  const lastSongKeyRef = useRef('');
  const toastTimerRef = useRef<number | null>(null);

  // Global JS runtime error & unhandled promise rejection logger (Section 2.7)
  useEffect(() => {
    const onError = (ev: ErrorEvent) => {
      postToHost('log-error', {
        message: `[window.error] ${ev.message} @ ${ev.filename}:${ev.lineno}:${ev.colno}`,
      });
    };
    const onRejection = (ev: PromiseRejectionEvent) => {
      postToHost('log-error', {
        message: `[unhandledrejection] ${String(ev.reason)}`,
      });
    };
    window.addEventListener('error', onError);
    window.addEventListener('unhandledrejection', onRejection);

    // Pre-warm offline Japanese Kuroshiro dictionary shortly after startup for instant romaji
    const warmTimer = window.setTimeout(() => warmupKuroshiro(), 2000);

    return () => {
      window.removeEventListener('error', onError);
      window.removeEventListener('unhandledrejection', onRejection);
      window.clearTimeout(warmTimer);
    };
  }, []);

  // Exit drag mode on Escape or when window becomes click-through locked
  useEffect(() => {
    if (config.clickThrough && dragMode) setDragMode(false);
  }, [config.clickThrough, dragMode]);

  useEffect(() => {
    if (!dragMode) return;
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') setDragMode(false);
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [dragMode]);

  useEffect(() => {
    const unsub = subscribeHostMessages((msg) => {
      switch (msg.type) {
        case 'config':
          setConfig(msg.payload);
          break;
        case 'playback':
          // Section 2.2.1: Immediately invalidate & clear stale search results on track change!
          if (msg.payload?.songKey && msg.payload.songKey !== lastSongKeyRef.current) {
            lastSongKeyRef.current = msg.payload.songKey;
            activeSearchReqRef.current = '';
            setSearchCandidates([]);
            setSearching(false);
          }
          setPlayback(msg.payload);
          break;
        case 'lyrics':
          setRawLyrics(msg.payload);
          break;
        case 'open-settings':
          setDragMode(false);
          setSearchOpen(false);
          setSettingsOpen(true);
          break;
        case 'open-search':
          setDragMode(false);
          setSettingsOpen(false);
          setSearchOpen(true);
          break;
        case 'search-results':
          if (msg.payload.requestId === activeSearchReqRef.current) {
            setSearchCandidates(msg.payload.candidates || []);
            setSearching(false);
          }
          break;
        case 'cache-stats':
          setCacheStats(msg.payload || { cacheBytes: 0, backupCount: 0 });
          break;
        case 'auto-calibration':
          setAutoCalStatus(msg.payload || null);
          break;
        case 'toast':
          if (msg.payload?.message) {
            setToastMsg(msg.payload.message);
            if (toastTimerRef.current !== null) window.clearTimeout(toastTimerRef.current);
            toastTimerRef.current = window.setTimeout(() => setToastMsg(null), 2600);
          }
          break;
      }
    });

    postToHost('frontend-ready');
    return () => {
      unsub();
      if (toastTimerRef.current !== null) window.clearTimeout(toastTimerRef.current);
    };
  }, []);

  // Offline Japanese Romaji fallback via Kuroshiro + Kuromoji
  useEffect(() => {
    if (!rawLyrics) {
      setLyrics(null);
      return;
    }

    setLyrics(rawLyrics);
    if (!config.autoRomajiFallback || rawLyrics.hasRomaji || !rawLyrics.needsRomajiFallback) {
      return;
    }

    let cancelled = false;
    enrichDocumentWithRomaji(rawLyrics)
      .then((enriched) => {
        if (!cancelled) setLyrics(enriched);
      })
      .catch(() => {});
    return () => {
      cancelled = true;
    };
  }, [rawLyrics, config.autoRomajiFallback]);

  const handleClearSearch = useCallback(() => {
    activeSearchReqRef.current = '';
    setSearchCandidates([]);
    setSearching(false);
  }, []);

  const handleSearch = useCallback((keyword: string, artist: string) => {
    const reqId = `${Date.now()}-${Math.random().toString(36).slice(2, 6)}`;
    activeSearchReqRef.current = reqId;
    setSearching(true);
    setSearchCandidates([]);
    postToHost('search-lyrics', { keyword, artist, requestId: reqId });
  }, []);

  // Strictly sharp square outer frame (borderRadius: 0) across ALL 5 backdrop states.
  // In Blur mode, DWM handles real-time transparent Gaussian blur so CSS uses ultra-light tint only (zero blackening!).
  const surfaceStyle = useMemo<React.CSSProperties>(() => {
    const { r, g, b, a } = argbHexToRgba(getEffectiveArgb(config));

    let background = 'transparent';
    let border = 'none';

    switch (config.backdropStyle) {
      case 'normal':
        background = `rgba(${r}, ${g}, ${b}, ${a})`;
        border = '1px solid rgba(255, 255, 255, 0.08)';
        break;
      case 'clear':
        background = a > 0.01 ? `rgba(${r}, ${g}, ${b}, ${a})` : 'transparent';
        border = 'none';
        break;
      case 'opaque':
        background = `rgb(${r}, ${g}, ${b})`;
        border = '1px solid rgba(255, 255, 255, 0.1)';
        break;
      case 'blur':
        // DWM composites the real-time translucent blur cleanly; keep CSS layer airy so wallpaper clearly shows through!
        background = `rgba(${r}, ${g}, ${b}, ${Math.min(0.18, a * 0.25)})`;
        border = '1px solid rgba(255, 255, 255, 0.08)';
        break;
      case 'acrylic':
        background = `rgba(${r}, ${g}, ${b}, ${Math.min(0.32, a * 0.36)})`;
        border = '1px solid rgba(255, 255, 255, 0.14)';
        break;
    }

    const accentColor = config.useSystemAccent && config.systemAccentHex ? config.systemAccentHex : '#fa243c';

    return {
      background,
      border,
      borderRadius: '0px',
      ['--accent-color' as string]: accentColor,
    };
  }, [config]);

  const showChrome = !config.clickThrough && (hovered || dragMode || settingsOpen || searchOpen);
  const canResizeFloating = !config.clickThrough && config.layoutMode === 'floating' && !settingsOpen && !searchOpen;

  return (
    <div
      className={`app-shell mode-${config.layoutMode} style-${config.backdropStyle} ${
        config.clickThrough ? 'is-locked' : ''
      } ${dragMode ? 'is-dragging-mode' : ''}`}
      style={surfaceStyle}
      onMouseEnter={() => setHovered(true)}
      onMouseLeave={() => setHovered(false)}
    >
      <LiquidGlassDefs />

      {/* 8-direction resize handles in floating unlocked mode (4 edges + 4 corners) */}
      {canResizeFloating &&
        RESIZE_EDGES.map((edge) => (
          <div
            key={edge}
            className={`resize-handle resize-${edge}`}
            onMouseDown={(e) => {
              if (e.button === 0) {
                e.stopPropagation();
                postToHost('start-resize', { edge });
              }
            }}
          />
        ))}

      <TopBar
        visible={showChrome}
        dragMode={dragMode}
        config={config}
        playback={playback}
        lyrics={lyrics}
        onToggleDragMode={() => {
          setSettingsOpen(false);
          setSearchOpen(false);
          setDragMode((v) => !v);
        }}
        onOpenSettings={() => {
          setDragMode(false);
          setSearchOpen(false);
          setSettingsOpen(true);
        }}
      />

      {/* Explicit Full-Window Drag Mode Scrim (Section 2.1) */}
      {dragMode && !config.clickThrough && (
        <div
          className="drag-mode-scrim"
          onMouseDown={(e) => {
            if (e.button === 0) {
              postToHost('start-drag');
            }
          }}
        >
          <div className="drag-mode-badge liquid-glass-bar">
            <Move size={18} />
            <div className="drag-mode-text">拖拽完成请再点击一次拖拽按钮</div>
            <div className="drag-mode-sub">按住此区域任意位置拖动窗口位置</div>
          </div>
        </div>
      )}

      <ErrorBoundary name="LyricsStage">
        <LyricsStage config={config} playback={playback} lyrics={lyrics} />
      </ErrorBoundary>

      {!dragMode && (
        <QuickControls
          visible={showChrome}
          config={config}
          playback={playback}
          onOpenSearch={() => {
            setSettingsOpen(false);
            setSearchOpen(true);
          }}
        />
      )}

      <ErrorBoundary name="SettingsPanel">
        <SettingsPanel
          open={settingsOpen}
          config={config}
          playback={playback}
          cacheStats={cacheStats}
          autoCalStatus={autoCalStatus}
          onClose={() => setSettingsOpen(false)}
        />
      </ErrorBoundary>

      <ErrorBoundary name="SearchModal">
        <SearchModal
          open={searchOpen}
          playback={playback}
          candidates={searchCandidates}
          searching={searching}
          onSearch={handleSearch}
          onClearResults={handleClearSearch}
          onClose={() => setSearchOpen(false)}
        />
      </ErrorBoundary>

      {toastMsg && <div className="toast-banner liquid-glass-bar">{toastMsg}</div>}
    </div>
  );
};

export default App;
