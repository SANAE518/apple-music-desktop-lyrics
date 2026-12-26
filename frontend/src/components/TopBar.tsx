import React from 'react';
import { Lock, Settings, Music2, PanelLeft, PanelRight, Move, RefreshCw, Zap, Sparkles } from 'lucide-react';
import type { AppConfig, LyricDocumentDto, PlaybackSnapshot } from '../types';
import { postToHost } from '../bridge';

interface TopBarProps {
  visible: boolean;
  dragMode: boolean;
  config: AppConfig;
  playback: PlaybackSnapshot | null;
  lyrics: LyricDocumentDto | null;
  onToggleDragMode: () => void;
  onOpenSettings: () => void;
}

/**
 * v1.2 Top Hover Bar (Section 2.1, Fig 6):
 * - Direct dragging on song info area is REMOVED to prevent accidental drags.
 * - Clicking the song info area opens or brings Windows Apple Music to the foreground.
 * - Clicking the 4-way arrow drag icon enters/exits explicit full-window Drag Mode.
 */
export const TopBar: React.FC<TopBarProps> = ({
  visible,
  dragMode,
  config,
  playback,
  lyrics,
  onToggleDragMode,
  onOpenSettings,
}) => {
  if (config.clickThrough) return null;

  const isSmooth = config.animationMode === 'smooth';

  return (
    <div className={`top-bar ${visible || dragMode ? 'is-visible' : ''} ${dragMode ? 'in-drag-mode' : ''}`}>
      <div className="top-bar-glass liquid-glass-bar">
        <button
          type="button"
          className="track-pill track-pill-btn"
          title="点击打开或前置 Apple Music"
          onClick={() => postToHost('open-apple-music')}
        >
          {playback?.coverDataUrl ? (
            <img src={playback.coverDataUrl} alt="" className="track-cover" />
          ) : (
            <div className="track-cover placeholder">
              <Music2 size={14} />
            </div>
          )}
          <div className="track-meta">
            <div className="track-title">
              {playback?.hasSession && playback.title
                ? playback.title
                : '未检测到 Apple Music 程序开启'}
            </div>
            <div className="track-sub">
              {playback?.hasSession && playback.artist
                ? `${playback.artist}${lyrics?.statusMessage ? ` · ${lyrics.statusMessage}` : ''}`
                : '点击此处可直接启动 Apple Music'}
            </div>
          </div>
        </button>

        <div className="top-actions">
          <button
            className={`lg-icon-btn ${isSmooth ? 'active-cool' : ''}`}
            title={isSmooth ? '当前：平稳无跳动（点击切换流体动效）' : '当前：Apple Music 流体动效（点击切换低负载模式）'}
            onClick={() =>
              postToHost('update-config', { animationMode: isSmooth ? 'fluid' : 'smooth' })
            }
          >
            {isSmooth ? <Zap size={13} /> : <Sparkles size={13} />}
          </button>
          <button
            className={`lg-icon-btn ${config.layoutMode === 'dock-left' && !dragMode ? 'active' : ''}`}
            title="左侧停靠"
            onClick={() => {
              if (dragMode) onToggleDragMode();
              postToHost('update-config', { layoutMode: 'dock-left' });
            }}
          >
            <PanelLeft size={13} />
          </button>
          <button
            className={`lg-icon-btn ${config.layoutMode === 'dock-right' && !dragMode ? 'active' : ''}`}
            title="右侧停靠"
            onClick={() => {
              if (dragMode) onToggleDragMode();
              postToHost('update-config', { layoutMode: 'dock-right' });
            }}
          >
            <PanelRight size={13} />
          </button>
          <button
            className={`lg-icon-btn ${dragMode ? 'active drag-active-pulse' : config.layoutMode === 'floating' ? 'active-soft' : ''}`}
            title={dragMode ? '点击退出拖拽模式并保存位置' : '点击进入全窗拖拽模式（拖离停靠自动转为自由浮动）'}
            onClick={onToggleDragMode}
          >
            <Move size={13} />
          </button>
          <button
            className="lg-icon-btn"
            title="重新抓取歌词"
            onClick={() => postToHost('refresh-lyrics')}
          >
            <RefreshCw size={13} />
          </button>
          <button
            className="lg-icon-btn"
            title="锁定鼠标穿透（锁定后右键系统托盘图标可解锁）"
            onClick={() => {
              if (dragMode) onToggleDragMode();
              postToHost('toggle-click-through');
            }}
          >
            <Lock size={13} />
          </button>
          <button
            className="lg-icon-btn"
            title="打开独立设置窗口"
            onClick={() => {
              if (dragMode) onToggleDragMode();
              onOpenSettings();
            }}
          >
            <Settings size={13} />
          </button>
        </div>
      </div>
    </div>
  );
};
