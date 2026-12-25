import React from 'react';
import { Lock, Settings, Music2, PanelLeft, PanelRight, Move, RefreshCw, Zap, Sparkles } from 'lucide-react';
import type { AppConfig, LyricDocumentDto, PlaybackSnapshot } from '../types';
import { postToHost } from '../bridge';

interface TopBarProps {
  visible: boolean;
  config: AppConfig;
  playback: PlaybackSnapshot | null;
  lyrics: LyricDocumentDto | null;
  onOpenSettings: () => void;
}

export const TopBar: React.FC<TopBarProps> = ({
  visible,
  config,
  playback,
  lyrics,
  onOpenSettings,
}) => {
  if (config.clickThrough) return null;

  const handleDragMouseDown = (e: React.MouseEvent) => {
    if ((e.target as HTMLElement).closest('button')) return;
    if (e.button === 0) {
      postToHost('start-drag');
    }
  };

  const isSmooth = config.animationMode === 'smooth';

  return (
    <div
      className={`top-bar ${visible ? 'is-visible' : ''}`}
      onMouseDown={handleDragMouseDown}
      title="按住拖拽可转为自由浮动窗口"
    >
      <div className="top-bar-glass liquid-glass-bar">
        <div className="track-pill">
          {playback?.coverDataUrl ? (
            <img src={playback.coverDataUrl} alt="" className="track-cover" />
          ) : (
            <div className="track-cover placeholder">
              <Music2 size={14} />
            </div>
          )}
          <div className="track-meta">
            <div className="track-title">
              {playback?.hasSession && playback.title ? playback.title : 'Apple Music 桌面歌词'}
            </div>
            <div className="track-sub">
              {playback?.hasSession && playback.artist ? playback.artist : '等待媒体播放'}
              {lyrics?.statusMessage ? ` · ${lyrics.statusMessage}` : ''}
            </div>
          </div>
        </div>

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
            className={`lg-icon-btn ${config.layoutMode === 'dock-left' ? 'active' : ''}`}
            title="左侧停靠 (Ctrl+Alt+←)"
            onClick={() => postToHost('update-config', { layoutMode: 'dock-left' })}
          >
            <PanelLeft size={13} />
          </button>
          <button
            className={`lg-icon-btn ${config.layoutMode === 'dock-right' ? 'active' : ''}`}
            title="右侧停靠 (Ctrl+Alt+→)"
            onClick={() => postToHost('update-config', { layoutMode: 'dock-right' })}
          >
            <PanelRight size={13} />
          </button>
          <button
            className={`lg-icon-btn ${config.layoutMode === 'floating' ? 'active' : ''}`}
            title="自由浮动（支持四边/四角缩放）"
            onClick={() => postToHost('update-config', { layoutMode: 'floating' })}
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
            title="锁定鼠标穿透 (Ctrl+Alt+L)"
            onClick={() => postToHost('toggle-click-through')}
          >
            <Lock size={13} />
          </button>
          <button
            className="lg-icon-btn"
            title="打开设置面板"
            onClick={onOpenSettings}
          >
            <Settings size={13} />
          </button>
        </div>
      </div>
    </div>
  );
};
