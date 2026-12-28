import React from 'react';
import { Lock, Settings, Music2, PanelLeft, PanelRight, Move, RotateCcw, RefreshCw } from 'lucide-react';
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
 * v1.6.1 Top Hover Bar (Fix #3 & Req #9):
 * - Normal state: clicking song info opens/focuses Windows Apple Music.
 * - Drag mode active (Fix #3): song info NEVER launches/focuses Apple Music; acts purely as drag area.
 * - Action bar order strictly locked (Req #9):
 *   左停靠 | 右停靠 | 拖拽 | 重置窗口和文本位置大小 | 重新抓取歌词 | 锁定穿透 | 设置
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

  return (
    <div className={`top-bar ${visible || dragMode ? 'is-visible' : ''} ${dragMode ? 'in-drag-mode' : ''}`}>
      <div className="top-bar-glass liquid-glass-bar">
        <button
          type="button"
          className={`track-pill track-pill-btn ${dragMode ? 'is-drag-disabled' : ''}`}
          title={
            dragMode
              ? '拖拽模式已激活：按住此处可拖动窗口位置（不跳转 Apple Music）'
              : '点击打开或前置 Apple Music'
          }
          onMouseDown={(e) => {
            if (dragMode && e.button === 0) {
              e.preventDefault();
              e.stopPropagation();
              postToHost('start-drag');
            }
          }}
          onClick={(e) => {
            if (dragMode) {
              e.preventDefault();
              e.stopPropagation();
              return;
            }
            postToHost('open-apple-music');
          }}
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
              {dragMode
                ? '拖拽模式中：按住窗口拖动，完成后再次点击拖拽按钮'
                : playback?.hasSession && playback.artist
                  ? `${playback.artist}${lyrics?.statusMessage ? ` · ${lyrics.statusMessage}` : ''}`
                  : '点击此处可直接启动 Apple Music'}
            </div>
          </div>
        </button>

        <div className="top-actions">
          <button
            type="button"
            data-top-action="dock-left"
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
            type="button"
            data-top-action="dock-right"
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
            type="button"
            data-top-action="drag"
            className={`lg-icon-btn ${dragMode ? 'active drag-active-pulse' : config.layoutMode === 'floating' ? 'active-soft' : ''}`}
            title={dragMode ? '点击退出拖拽模式并保存位置' : '点击进入全窗拖拽模式（拖离停靠自动转为自由浮动）'}
            onClick={onToggleDragMode}
          >
            <Move size={13} />
          </button>
          <button
            type="button"
            data-top-action="reset-window-and-text"
            className="lg-icon-btn"
            title="重置窗口和文本位置大小"
            onClick={() => {
              if (dragMode) onToggleDragMode();
              postToHost('reset-window-and-text');
            }}
          >
            <RotateCcw size={13} />
          </button>
          <button
            type="button"
            data-top-action="refresh-lyrics"
            className="lg-icon-btn"
            title="重新抓取歌词"
            onClick={() => postToHost('refresh-lyrics')}
          >
            <RefreshCw size={13} />
          </button>
          <button
            type="button"
            data-top-action="lock"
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
            type="button"
            data-top-action="settings"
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
