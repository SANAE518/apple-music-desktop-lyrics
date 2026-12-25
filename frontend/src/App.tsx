import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  argbHexToRgba,
  DEFAULT_CONFIG,
  getActiveArgb,
  type AppConfig,
  type LyricDocumentDto,
  type LyricSearchCandidate,
  type PlaybackSnapshot,
} from './types';
import { postToHost, subscribeHostMessages } from './bridge';
import { enrichDocumentWithRomaji } from './services/romajiService';
import { LiquidGlassDefs } from './components/LiquidGlassDefs';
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

  const [hovered, setHovered] = useState(false);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [searchOpen, setSearchOpen] = useState(false);
  const [searchCandidates, setSearchCandidates] = useState<LyricSearchCandidate[]>([]);
  const [searching, setSearching] = useState(false);
  const activeSearchReqRef = useRef('');

  useEffect(() => {
    const unsub = subscribeHostMessages((msg) => {
      switch (msg.type) {
        case 'config':
          setConfig(msg.payload);
          break;
        case 'playback':
          setPlayback(msg.payload);
          break;
        case 'lyrics':
          setRawLyrics(msg.payload);
          break;
        case 'open-settings':
          setSearchOpen(false);
          setSettingsOpen(true);
          break;
        case 'open-search':
          setSettingsOpen(false);
          setSearchOpen(true);
          break;
        case 'search-results':
          if (msg.payload.requestId === activeSearchReqRef.current) {
            setSearchCandidates(msg.payload.candidates || []);
            setSearching(false);
          }
          break;
      }
    });

    postToHost('frontend-ready');
    return unsub;
  }, []);

  // Tier 4: Offline Japanese Romaji fallback via Kuroshiro + Kuromoji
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
    enrichDocumentWithRomaji(rawLyrics).then((enriched) => {
      if (!cancelled) setLyrics(enriched);
    });
    return () => {
      cancelled = true;
    };
  }, [rawLyrics, config.autoRomajiFallback]);

  const handleSearch = useCallback((keyword: string, artist: string) => {
    const reqId = `${Date.now()}-${Math.random().toString(36).slice(2, 6)}`;
    activeSearchReqRef.current = reqId;
    setSearching(true);
    setSearchCandidates([]);
    postToHost('search-lyrics', { keyword, artist, requestId: reqId });
  }, []);

  // v1.1: Strictly sharp square outer frame (borderRadius: 0) across ALL 5 backdrop states,
  // and 100% pure transparent surface in Clear mode (zero tint, zero border, zero shadow).
  const surfaceStyle = useMemo<React.CSSProperties>(() => {
    const { r, g, b, a } = argbHexToRgba(getActiveArgb(config));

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
        background = `rgba(${r}, ${g}, ${b}, ${Math.min(0.4, a * 0.4)})`;
        border = '1px solid rgba(255, 255, 255, 0.08)';
        break;
      case 'acrylic':
        background = `rgba(${r}, ${g}, ${b}, ${Math.min(0.32, a * 0.32)})`;
        border = '1px solid rgba(255, 255, 255, 0.12)';
        break;
    }

    return {
      background,
      border,
      borderRadius: '0px',
    };
  }, [config]);

  const showChrome = !config.clickThrough && (hovered || settingsOpen || searchOpen);
  const canResizeFloating = !config.clickThrough && config.layoutMode === 'floating' && !settingsOpen && !searchOpen;

  return (
    <div
      className={`app-shell mode-${config.layoutMode} style-${config.backdropStyle} ${
        config.clickThrough ? 'is-locked' : ''
      }`}
      style={surfaceStyle}
      onMouseEnter={() => setHovered(true)}
      onMouseLeave={() => setHovered(false)}
    >
      <LiquidGlassDefs />

      {/* 8-direction resize handles in floating unlocked mode */}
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
        config={config}
        playback={playback}
        lyrics={lyrics}
        onOpenSettings={() => {
          setSearchOpen(false);
          setSettingsOpen(true);
        }}
      />

      <LyricsStage config={config} playback={playback} lyrics={lyrics} />

      <QuickControls
        visible={showChrome}
        config={config}
        playback={playback}
        onOpenSearch={() => {
          setSettingsOpen(false);
          setSearchOpen(true);
        }}
      />

      <SettingsPanel open={settingsOpen} config={config} onClose={() => setSettingsOpen(false)} />

      <SearchModal
        open={searchOpen}
        playback={playback}
        candidates={searchCandidates}
        searching={searching}
        onSearch={handleSearch}
        onClose={() => setSearchOpen(false)}
      />
    </div>
  );
};

export default App;
