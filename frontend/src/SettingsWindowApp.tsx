import React, { useCallback, useEffect, useRef, useState } from 'react';
import {
  Palette,
  SlidersHorizontal,
  KeyRound,
  Wrench,
  Info,
  Minus,
  Square,
  Copy,
  X,
} from 'lucide-react';
import {
  DEFAULT_CONFIG,
  type AppConfig,
  type AppMetaInfo,
  type AutoCalibrationStatus,
  type CacheStats,
  type CrashReportInfo,
  type PlaybackSnapshot,
  type UpdateStateInfo,
  type WindowMetricsInfo,
} from './types';
import { postToHost, subscribeHostMessages } from './bridge';
import { ErrorBoundary } from './components/ErrorBoundary';
import { SettingsPanel, type SettingsCategory } from './components/SettingsPanel';
import { CrashReportModal } from './components/CrashReportModal';

const NAV_TABS: {
  id: SettingsCategory;
  label: string;
  icon: React.ReactNode;
}[] = [
  { id: 'appearance', label: '外观', icon: <Palette size={13} /> },
  { id: 'lyrics', label: '歌词与延迟', icon: <SlidersHorizontal size={13} /> },
  { id: 'sources', label: '授权与音源', icon: <KeyRound size={13} /> },
  { id: 'maintenance', label: '维护', icon: <Wrench size={13} /> },
  { id: 'about', label: '关于', icon: <Info size={13} /> },
];

const RESIZE_EDGES = ['n', 's', 'w', 'e', 'nw', 'ne', 'sw', 'se'] as const;

const DEFAULT_META: AppMetaInfo = {
  version: '1.6.1',
  repoUrl: 'https://github.com/SANAE518/apple-music-desktop-lyrics',
  logsDir: '',
  changelogMarkdown: '',
};

const DEFAULT_UPDATE_STATE: UpdateStateInfo = {
  status: 'idle',
  currentVersion: '1.6.1',
  progressPercent: 0,
  message: '当前版本 v1.6.1',
};

const DEFAULT_WINDOW_METRICS: WindowMetricsInfo = {
  monitorWidthPx: 1920,
  monitorHeightPx: 1080,
  maxWidthPx: 960,
  maxHeightPx: 1080,
  currentWidthPx: 460,
  currentHeightPx: 820,
  isTaskbarAutoHide: false,
};

/**
 * v1.5 Standalone Desktop Settings Window Root (Chrome-style unified 44px embedded titlebar):
 * Mounted when loaded with `?view=settings` inside `SettingsWindowForm.cs`.
 * Real-time bi-directional sync with the main lyrics overlay via the shared host bridge.
 */
export const SettingsWindowApp: React.FC = () => {
  const [activeCategory, setActiveCategory] = useState<SettingsCategory>('appearance');
  const [config, setConfig] = useState<AppConfig>(DEFAULT_CONFIG);
  const [playback, setPlayback] = useState<PlaybackSnapshot | null>(null);
  const [cacheStats, setCacheStats] = useState<CacheStats>({ cacheBytes: 0, backupCount: 0 });
  const [autoCalStatus, setAutoCalStatus] = useState<AutoCalibrationStatus | null>(null);
  const [appMeta, setAppMeta] = useState<AppMetaInfo>(DEFAULT_META);
  const [windowMetrics, setWindowMetrics] = useState<WindowMetricsInfo>(DEFAULT_WINDOW_METRICS);
  const [updateState, setUpdateState] = useState<UpdateStateInfo>(DEFAULT_UPDATE_STATE);
  const [pendingCrash, setPendingCrash] = useState<CrashReportInfo | null>(null);
  const [maximized, setMaximized] = useState(false);
  const [toastMsg, setToastMsg] = useState<string | null>(null);
  const toastTimerRef = useRef<number | null>(null);

  const showToast = useCallback((message: string) => {
    setToastMsg(message);
    if (toastTimerRef.current !== null) window.clearTimeout(toastTimerRef.current);
    toastTimerRef.current = window.setTimeout(() => setToastMsg(null), 2600);
  }, []);

  useEffect(() => {
    const unsub = subscribeHostMessages((msg) => {
      switch (msg.type) {
        case 'config':
          setConfig(msg.payload);
          break;
        case 'playback':
          setPlayback(msg.payload);
          break;
        case 'cache-stats':
          setCacheStats(msg.payload || { cacheBytes: 0, backupCount: 0 });
          break;
        case 'auto-calibration':
          setAutoCalStatus(msg.payload || null);
          break;
        case 'app-meta':
          if (msg.payload) setAppMeta(msg.payload);
          break;
        case 'window-metrics':
          if (msg.payload) setWindowMetrics(msg.payload);
          break;
        case 'update-state':
          if (msg.payload) setUpdateState(msg.payload);
          break;
        case 'pending-crash-report':
          setPendingCrash(msg.payload || null);
          break;
        case 'settings-window-state':
          setMaximized(Boolean(msg.payload?.maximized));
          break;
        case 'toast':
          if (msg.payload?.message) showToast(msg.payload.message);
          break;
      }
    });

    postToHost('settings-ready');
    return () => {
      unsub();
      if (toastTimerRef.current !== null) window.clearTimeout(toastTimerRef.current);
    };
  }, [showToast]);

  const accentColor =
    config.useSystemAccent && config.systemAccentHex ? config.systemAccentHex : '#fa243c';

  const handleDragPointerDown = (e: React.PointerEvent<HTMLDivElement>) => {
    if (e.button !== 0) return;
    try {
      e.currentTarget.setPointerCapture(e.pointerId);
    } catch {
      // Ignore
    }
    postToHost('settings-window-drag-begin');
  };

  const handleDragPointerMove = (e: React.PointerEvent<HTMLDivElement>) => {
    if (e.buttons !== 1) return;
    if ((e.currentTarget as HTMLDivElement).hasPointerCapture?.(e.pointerId)) {
      postToHost('settings-window-drag-move');
    }
  };

  const handleDragPointerEnd = (e: React.PointerEvent<HTMLDivElement>) => {
    try {
      if (e.currentTarget.hasPointerCapture?.(e.pointerId)) {
        e.currentTarget.releasePointerCapture(e.pointerId);
      }
    } catch {
      // Ignore
    }
  };

  return (
    <div
      className={`settings-window-root ${maximized ? 'is-maximized' : ''}`}
      style={{ ['--accent-color' as string]: accentColor }}
    >
      {!maximized &&
        RESIZE_EDGES.map((edge) => (
          <div
            key={edge}
            className={`settings-resize-handle settings-resize-${edge}`}
            onMouseDown={(e) => {
              if (e.button === 0) {
                e.stopPropagation();
                postToHost('settings-window-resize', { edge });
              }
            }}
          />
        ))}

      {/* Unified 44px Chrome-style Embedded Topbar */}
      <header className="settings-chrome-bar">
        <div className="settings-chrome-left">
          <div className="settings-app-logo" aria-label="Apple Music 桌面歌词设置">
            <img
              className="settings-app-logo-img"
              src="./logo-l.png"
              alt="L"
              draggable={false}
            />
          </div>

          <nav className="settings-tabs" role="tablist" aria-label="设置分类">
            {NAV_TABS.map((tab) => {
              const active = activeCategory === tab.id;
              return (
                <button
                  key={tab.id}
                  type="button"
                  role="tab"
                  aria-selected={active}
                  data-tab={tab.id}
                  className={`settings-tab ${active ? 'is-active' : ''}`}
                  onClick={() => setActiveCategory(tab.id)}
                >
                  {tab.icon}
                  <span>{tab.label}</span>
                  {tab.id === 'about' && updateState.status === 'available' && (
                    <span className="tab-update-dot" aria-label="有新版本" />
                  )}
                </button>
              );
            })}
          </nav>
        </div>

        {/* Center draggable hotzone (drag to move window, double-click to maximize/restore) */}
        <div
          className="settings-drag-zone"
          data-tauri-drag-region=""
          onPointerDown={handleDragPointerDown}
          onPointerMove={handleDragPointerMove}
          onPointerUp={handleDragPointerEnd}
          onPointerCancel={handleDragPointerEnd}
          onDoubleClick={() => postToHost('settings-window-toggle-maximize')}
          title="按住拖动窗口，双击最大化/还原"
        />

        <div className="settings-chrome-right">
          <div className="settings-sync-pill" title="所有更改都会实时同步到主歌词窗口">
            <span className="sync-dot" />
            <span>已实时同步</span>
          </div>

          <div className="settings-titlebar-divider" />

          <div className="settings-window-controls">
            <button
              type="button"
              className="settings-win-btn"
              data-action="minimize"
              title="最小化"
              aria-label="最小化"
              onClick={() => postToHost('settings-window-minimize')}
            >
              <Minus size={14} strokeWidth={1.8} />
            </button>
            <button
              type="button"
              className="settings-win-btn"
              data-action="maximize"
              title={maximized ? '还原' : '最大化'}
              aria-label={maximized ? '还原' : '最大化'}
              onClick={() => postToHost('settings-window-toggle-maximize')}
            >
              {maximized ? (
                <Copy size={12.5} strokeWidth={1.7} />
              ) : (
                <Square size={12.5} strokeWidth={1.7} />
              )}
            </button>
            <button
              type="button"
              className="settings-win-btn is-close"
              data-action="close"
              title="关闭"
              aria-label="关闭"
              onClick={() => postToHost('settings-window-close')}
            >
              <X size={15} strokeWidth={1.8} />
            </button>
          </div>
        </div>
      </header>

      <ErrorBoundary name="SettingsWindow">
        <SettingsPanel
          activeCategory={activeCategory}
          config={config}
          playback={playback}
          cacheStats={cacheStats}
          autoCalStatus={autoCalStatus}
          appMeta={appMeta}
          windowMetrics={windowMetrics}
          updateState={updateState}
          onNotify={showToast}
        />
      </ErrorBoundary>

      <CrashReportModal report={pendingCrash} onDismiss={() => setPendingCrash(null)} />

      {toastMsg && <div className="toast-banner settings-toast">{toastMsg}</div>}
    </div>
  );
};

export default SettingsWindowApp;
