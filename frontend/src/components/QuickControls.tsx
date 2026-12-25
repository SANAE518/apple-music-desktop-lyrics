import React, { useState } from 'react';
import { Languages, Search, Minus, Plus, MessageSquareText } from 'lucide-react';
import type { AppConfig, PlaybackSnapshot } from '../types';
import { postToHost } from '../bridge';

interface QuickControlsProps {
  visible: boolean;
  config: AppConfig;
  playback: PlaybackSnapshot | null;
  onOpenSearch: () => void;
}

export const QuickControls: React.FC<QuickControlsProps> = ({
  visible,
  config,
  playback,
  onOpenSearch,
}) => {
  const [offsetScope, setOffsetScope] = useState<'song' | 'global'>('song');

  if (config.clickThrough) return null;

  const songKey = playback?.songKey || '';
  const songOffset = songKey ? config.songOffsetsMs[songKey] || 0 : 0;
  const displayedOffset = offsetScope === 'song' ? songOffset : config.globalOffsetMs;
  const totalOffset = songOffset + config.globalOffsetMs;

  const handleStep = (deltaMs: number) => {
    postToHost('adjust-offset', { deltaMs, scope: offsetScope, reset: false });
  };

  const handleReset = () => {
    if (offsetScope === 'global') {
      postToHost('update-config', { globalOffsetMs: 200 });
    } else {
      postToHost('adjust-offset', { deltaMs: 0, scope: 'song', reset: true });
    }
  };

  return (
    <div className={`quick-controls ${visible ? 'is-visible' : ''}`}>
      {/* Liquid Glass ±50ms Timing Offset Pill */}
      <div
        className="lg-pill offset-pill"
        title={`当前总补偿: ${totalOffset >= 0 ? '+' : ''}${totalOffset}ms（点击中间数值重置）`}
      >
        <button
          className="scope-chip"
          onClick={() => setOffsetScope((s) => (s === 'song' ? 'global' : 'song'))}
          title="切换单曲偏移 / 全局补偿（全局默认 +200ms）"
        >
          {offsetScope === 'song' ? '单曲' : '全局'}
        </button>
        <button className="mini-step" onClick={() => handleStep(-50)} title="歌词延后 50ms (-50ms)">
          <Minus size={12} />
        </button>
        <button className="offset-value" onClick={handleReset} title="点击重置偏移">
          {displayedOffset >= 0 ? `+${displayedOffset}` : displayedOffset}ms
        </button>
        <button className="mini-step" onClick={() => handleStep(50)} title="歌词提前 50ms (+50ms)">
          <Plus size={12} />
        </button>
      </div>

      {/* Liquid Glass Pronunciation (Romaji) & Translation Toggles */}
      <div className="quick-row">
        <button
          className={`lg-pill pill-btn ${config.showRomaji ? 'active' : ''}`}
          onClick={() => postToHost('update-config', { showRomaji: !config.showRomaji })}
          title="显示 / 隐藏罗马音发音"
        >
          <MessageSquareText size={14} />
          <span>{config.showRomaji ? '隐藏发音' : '显示发音'}</span>
        </button>

        <button
          className={`lg-pill pill-btn ${config.showTranslation ? 'active' : ''}`}
          onClick={() => postToHost('update-config', { showTranslation: !config.showTranslation })}
          title="显示 / 隐藏中文翻译"
        >
          <Languages size={14} />
          <span>{config.showTranslation ? '译文开' : '译文关'}</span>
        </button>

        <button
          className="lg-pill pill-btn icon-only"
          onClick={onOpenSearch}
          title="手动搜索 / 重新匹配歌词或译文"
        >
          <Search size={14} />
        </button>
      </div>
    </div>
  );
};
