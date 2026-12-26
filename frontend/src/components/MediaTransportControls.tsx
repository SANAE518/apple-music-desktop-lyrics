import React from 'react';
import { Pause, Play, SkipBack, SkipForward } from 'lucide-react';
import { postToHost } from '../bridge';
import type { PlaybackSnapshot } from '../types';

interface MediaTransportControlsProps {
  visible: boolean;
  clickThrough: boolean;
  playback: PlaybackSnapshot | null;
}

/**
 * v1.4 Bottom-left hover-revealed translucent playback transport capsule.
 *   - Hidden by default so lyrics remain completely unobstructed; fades in cleanly on window hover
 *     (matching TopBar & bottom-right QuickControls).
 *   - Strictly routes commands only to the bound Apple Music SMTC session; disables when Apple Music
 *     is not running and never intercepts desktop clicks when click-through is locked.
 */
export const MediaTransportControls: React.FC<MediaTransportControlsProps> = ({
  visible,
  clickThrough,
  playback,
}) => {
  if (clickThrough) {
    return null;
  }

  const hasSession = Boolean(playback?.hasSession && playback?.isAppleMusic);
  const isPlaying = Boolean(hasSession && playback?.isPlaying);

  return (
    <div
      className={`media-transport-dock ${visible ? 'is-visible' : ''} ${!hasSession ? 'is-disabled' : ''}`}
      role="group"
      aria-label="Apple Music 播放控制"
    >
      <div className="media-transport-capsule lg-pill">
        <button
          type="button"
          className="transport-btn"
          data-media-action="previous"
          disabled={!hasSession}
          title={hasSession ? '上一首（仅控 Apple Music）' : '未检测到 Apple Music 运行'}
          aria-label="上一首"
          onClick={() => hasSession && postToHost('media-previous')}
        >
          <SkipBack size={13} strokeWidth={2.1} />
        </button>

        <button
          type="button"
          className="transport-btn is-primary"
          data-media-action="toggle-play-pause"
          disabled={!hasSession}
          title={
            hasSession
              ? isPlaying
                ? '暂停（仅控 Apple Music）'
                : '播放（仅控 Apple Music）'
              : '未检测到 Apple Music 运行'
          }
          aria-label={isPlaying ? '暂停' : '播放'}
          onClick={() => hasSession && postToHost('media-toggle-play-pause')}
        >
          {isPlaying ? (
            <Pause size={13.5} strokeWidth={2.2} fill="currentColor" />
          ) : (
            <Play size={13.5} strokeWidth={2.2} fill="currentColor" style={{ marginLeft: 1 }} />
          )}
        </button>

        <button
          type="button"
          className="transport-btn"
          data-media-action="next"
          disabled={!hasSession}
          title={hasSession ? '下一首（仅控 Apple Music）' : '未检测到 Apple Music 运行'}
          aria-label="下一首"
          onClick={() => hasSession && postToHost('media-next')}
        >
          <SkipForward size={13} strokeWidth={2.1} />
        </button>
      </div>
    </div>
  );
};
