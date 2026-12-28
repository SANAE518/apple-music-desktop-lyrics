import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Move } from 'lucide-react';
import {
  argbHexToRgba,
  DEFAULT_CONFIG,
  getEffectiveArgb,
  type AppConfig,
  type CrashReportInfo,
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
import { MediaTransportControls } from './components/MediaTransportControls';
import { SearchModal } from './components/SearchModal';
import { CrashReportModal } from './components/CrashReportModal';

const RESIZE_EDGES = ['n', 's', 'w', 'e', 'nw', 'ne', 'sw', 'se'] as const;

export const App: React.FC = () => {
  const [config, setConfig] = useState<AppConfig>(DEFAULT_CONFIG);
  const [playback, setPlayback] = useState<PlaybackSnapshot | null>(null);
  const [rawLyrics, setRawLyrics] = useState<LyricDocumentDto | null>(null);
  const [lyrics, setLyrics] = useState<LyricDocumentDto | null>(null);

  const [hovered, setHovered] = useState(false);
  const [dragMode, setDragMode] = useState(false);
  const [searchOpen, setSearchOpen] = useState(false);
  const [searchCandidates, setSearchCandidates] = useState<LyricSearchCandidate[]>([]);
  const [searching, setSearching] = useState(false);
  const [toastMsg, setToastMsg] = useState<string | null>(null);
  const [revealCounter, setRevealCounter] = useState(0);
  const [pendingCrash, setPendingCrash] = useState<CrashReportInfo | null>(null);

  const activeSearchReqRef = useRef('');
  const lastSongKeyRef = useRef('');
  const lastAcceptedReqIdRef = useRef(0);
  const toastTimerRef = useRef<number | null>(null);
  const readySignaledRef = useRef(false);

  // Global JS runtime error & unhandled promise rejection sanitized crash logger (Section 2.7 / Req #6)
  useEffect(() => {
    const onError = (ev: ErrorEvent) => {
      const msg = ev.message || '';
      // Ignore benign Chromium ResizeObserver loop notifications (never real crashes)
      if (
        msg.includes('ResizeObserver loop completed') ||
        msg.includes('ResizeObserver loop limit exceeded')
      ) {
        return;
      }
      postToHost('report-frontend-crash', {
        source: 'window.error',
        message: `${msg} @ ${ev.filename}:${ev.lineno}:${ev.colno}`,
      });
    };
    const onRejection = (ev: PromiseRejectionEvent) => {
      postToHost('report-frontend-crash', {
        source: 'unhandledrejection',
        message: String(ev.reason),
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

  // Exit drag mode when window becomes click-through locked (zero app hotkeys per v1.3)
  useEffect(() => {
    if (config.clickThrough && dragMode) setDragMode(false);
  }, [config.clickThrough, dragMode]);

  // v1.6 (P0 #3 Dual Insurance): Temporarily suspend OS-level click-through whenever any interactive modal
  // is mounted inside the main window, and restore the user's click-through state immediately upon dismissal.
  useEffect(() => {
    postToHost('set-modal-active', { active: searchOpen || Boolean(pendingCrash) });
    return () => {
      postToHost('set-modal-active', { active: false });
    };
  }, [searchOpen, pendingCrash]);

  useEffect(() => {
    const unsub = subscribeHostMessages((msg) => {
      switch (msg.type) {
        case 'config':
          setConfig(msg.payload);
          break;
        case 'playback':
          // v1.6.1 (Fix #10): Immediately clear previous track lyrics & stale search results on frame 0
          if (!msg.payload?.hasSession) {
            lastSongKeyRef.current = '';
            lastAcceptedReqIdRef.current = 0;
            activeSearchReqRef.current = '';
            setSearchCandidates([]);
            setSearching(false);
            setRawLyrics(null);
            setLyrics(null);
          } else if (
            msg.payload?.songKey &&
            msg.payload.songKey.toLowerCase() !== lastSongKeyRef.current.toLowerCase()
          ) {
            lastSongKeyRef.current = msg.payload.songKey;
            activeSearchReqRef.current = '';
            setSearchCandidates([]);
            setSearching(false);
            setRawLyrics(null);
            setLyrics(null);
          }
          setPlayback(msg.payload);
          break;
        case 'lyrics': {
          const doc = msg.payload || null;
          if (!doc) {
            setRawLyrics(null);
            break;
          }
          // Strictly discard stale cross-track or out-of-order async lyrics responses
          if (
            lastSongKeyRef.current &&
            doc.songKey &&
            doc.songKey.toLowerCase() !== lastSongKeyRef.current.toLowerCase()
          ) {
            break;
          }
          if (typeof doc.requestId === 'number' && doc.requestId > 0) {
            if (doc.requestId < lastAcceptedReqIdRef.current) {
              break;
            }
            lastAcceptedReqIdRef.current = doc.requestId;
          }
          setRawLyrics(doc);
          break;
        }
        case 'main-window-revealed':
          setRevealCounter((n) => n + 1);
          break;
        case 'pending-crash-report':
          setPendingCrash(msg.payload || null);
          break;
        case 'open-search':
          setDragMode(false);
          setSearchOpen(true);
          break;
        case 'search-results':
          if (msg.payload.requestId === activeSearchReqRef.current) {
            setSearchCandidates(msg.payload.candidates || []);
            setSearching(false);
          }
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

  // v1.5 Requirement #4: Splash Screen Readiness Gate (`lyrics-ready`)
  // Fires once after SMTC state arrives, FINAL lyrics (not 0-line placeholder or pre-upgrade draft)
  // are parsed & mounted, fonts are ready, and 2 animation frames have snapped layout cleanly to 50% center.
  useEffect(() => {
    if (readySignaledRef.current || !playback) return;
    const isIdleReady = !playback.hasSession || !playback.title;
    const sameTrack = !playback.songKey || !lyrics?.songKey || lyrics.songKey === playback.songKey;
    const isFinalDoc = Boolean(lyrics && lyrics.isFinal !== false);
    const hasContentOrTerminalMiss = Boolean(
      lyrics &&
        (lyrics.lines.length > 0 ||
          (lyrics.primarySource === 'none' && !(lyrics.statusMessage || '').includes('检索')))
    );
    const isTrackReady = Boolean(playback.hasSession && sameTrack && isFinalDoc && hasContentOrTerminalMiss);
    if (!isIdleReady && !isTrackReady) return;

    let cancelled = false;
    const fontsReady = document.fonts ? document.fonts.ready : Promise.resolve();
    fontsReady.then(() => {
      if (cancelled || readySignaledRef.current) return;
      requestAnimationFrame(() => {
        requestAnimationFrame(() => {
          if (cancelled || readySignaledRef.current) return;
          readySignaledRef.current = true;
          postToHost('lyrics-ready');
        });
      });
    });

    return () => {
      cancelled = true;
    };
  }, [playback, lyrics]);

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
    const blurStrength = Math.max(0, Math.min(100, config.blurStrength ?? 50));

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
      case 'blur': {
        // v1.6.1 Continuous Composition Blur:
        // Windows.UI.Composition drives pure continuous GaussianBlur (0%..100%) on the GPU behind WebView2,
        // while CSS applies the exact brightness/opacity-folded tint consistently across 0%..100% with ZERO tint cliff!
        background = a > 0.01 ? `rgba(${r}, ${g}, ${b}, ${Math.min(0.65, a)})` : 'transparent';
        border = '1px solid rgba(255, 255, 255, 0.08)';
        break;
      }
      case 'acrylic':
        background = `rgba(${r}, ${g}, ${b}, ${Math.min(0.68, Math.max(0.22, a))})`;
        border = '1px solid rgba(255, 255, 255, 0.14)';
        break;
    }

    const accentColor = config.useSystemAccent && config.systemAccentHex ? config.systemAccentHex : '#fa243c';

    return {
      background,
      border,
      borderRadius: '0px',
      backdropFilter: 'none',
      WebkitBackdropFilter: 'none',
      ['--accent-color' as string]: accentColor,
      ['--blur-strength' as string]: String(blurStrength),
    };
  }, [config]);

  const showChrome = !config.clickThrough && (hovered || dragMode || searchOpen);
  // v1.6 (P0 #6): Enable edge width resize in ALL unlocked modes (dock-left: 'e', dock-right: 'w', floating: all 8 edges)
  const activeResizeEdges: readonly string[] = useMemo(() => {
    if (config.clickThrough || searchOpen) return [];
    if (config.layoutMode === 'dock-left') return ['e'];
    if (config.layoutMode === 'dock-right') return ['w'];
    return RESIZE_EDGES;
  }, [config.clickThrough, config.layoutMode, searchOpen]);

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

      {/* Resize handles: 8 edges in floating mode, inner vertical edge in dock-left / dock-right modes */}
      {activeResizeEdges.map((edge) => (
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
          setSearchOpen(false);
          setDragMode((v) => !v);
        }}
        onOpenSettings={() => {
          setDragMode(false);
          setSearchOpen(false);
          postToHost('open-settings');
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
        <LyricsStage
          config={config}
          playback={playback}
          lyrics={lyrics}
          revealCounter={revealCounter}
        />
      </ErrorBoundary>

      {!dragMode && (
        <>
          <MediaTransportControls
            visible={showChrome}
            clickThrough={config.clickThrough}
            playback={playback}
          />
          <QuickControls
            visible={showChrome}
            config={config}
            playback={playback}
            onOpenSearch={() => {
              setSearchOpen(true);
            }}
          />
        </>
      )}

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

      <CrashReportModal report={pendingCrash} onDismiss={() => setPendingCrash(null)} />

      {toastMsg && <div className="toast-banner liquid-glass-bar">{toastMsg}</div>}
    </div>
  );
};

export default App;
