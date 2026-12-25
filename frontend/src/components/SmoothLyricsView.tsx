import React, { useEffect, useMemo, useRef, useState } from 'react';
import type { AppConfig, LyricDocumentDto, PlaybackSnapshot } from '../types';

interface SmoothLyricsViewProps {
  config: AppConfig;
  playback: PlaybackSnapshot | null;
  lyrics: LyricDocumentDto | null;
}

/**
 * v1.1 Animation Mode B: Low-Load Smooth Switching (正常平稳切换 / 无跳动低负载模式)
 * - Zero filter:blur, zero spring bounce, zero per-word scaling or 120fps mask updates.
 * - Lightweight 100ms clock tick only triggers React state update when the active line index changes.
 * - Preserves full 3-layer typography (Original + Romaji + Chinese Translation).
 */
export const SmoothLyricsView: React.FC<SmoothLyricsViewProps> = ({ config, playback, lyrics }) => {
  const lines = useMemo(
    () => (lyrics?.lines || []).filter((l) => l.original && l.original.trim().length > 0 && !l.isBG),
    [lyrics]
  );

  const [activeIndex, setActiveIndex] = useState<number>(-1);
  const containerRef = useRef<HTMLDivElement | null>(null);
  const lineRefs = useRef<(HTMLDivElement | null)[]>([]);

  const songKey = playback?.songKey || '';
  const totalOffsetMs = config.globalOffsetMs + (songKey ? config.songOffsetsMs[songKey] || 0 : 0);

  // Lightweight 100ms index resolver — zero per-frame layout work
  useEffect(() => {
    if (lines.length === 0) {
      setActiveIndex(-1);
      return;
    }

    const computeIndex = () => {
      if (!playback || !playback.hasSession) return -1;
      const elapsed = playback.isPlaying ? Math.max(0, Date.now() - playback.anchorUnixMs) : 0;
      const nowMs = Math.max(0, playback.positionMs + elapsed + totalOffsetMs);

      // Find latest line whose startTime <= nowMs
      let idx = -1;
      for (let i = 0; i < lines.length; i++) {
        if (lines[i].startTime <= nowMs) idx = i;
        else break;
      }
      return idx;
    };

    setActiveIndex(computeIndex());
    if (!playback?.isPlaying) return;

    const id = window.setInterval(() => {
      const next = computeIndex();
      setActiveIndex((prev) => (prev === next ? prev : next));
    }, 100);

    return () => window.clearInterval(id);
  }, [lines, playback, totalOffsetMs]);

  // Smooth linear/ease-out scroll without spring bounce whenever activeIndex changes
  useEffect(() => {
    const container = containerRef.current;
    if (!container) return;
    if (activeIndex < 0) {
      container.scrollTo({ top: 0, behavior: 'smooth' });
      return;
    }
    const targetEl = lineRefs.current[activeIndex];
    if (!targetEl) return;

    const anchorOffset = container.clientHeight * 0.34;
    const targetTop = Math.max(0, targetEl.offsetTop - anchorOffset);
    container.scrollTo({ top: targetTop, behavior: 'smooth' });
  }, [activeIndex, lines]);

  if (lines.length === 0) {
    return null;
  }

  return (
    <div ref={containerRef} className={`smooth-lyrics-scroll align-${config.textAlign}`}>
      <div className="smooth-lyrics-pad-top" />
      {lines.map((line, idx) => {
        const isActive = idx === activeIndex;
        const isPast = activeIndex >= 0 && idx < activeIndex;
        return (
          <div
            key={`${line.key}-${idx}`}
            ref={(el) => {
              lineRefs.current[idx] = el;
            }}
            className={`smooth-line ${isActive ? 'is-active' : isPast ? 'is-past' : 'is-upcoming'} ${
              line.isDuet ? 'is-duet' : ''
            }`}
          >
            <div className="smooth-original">{line.original}</div>
            {config.showRomaji && line.romanLyric && (
              <div className="smooth-romaji">{line.romanLyric}</div>
            )}
            {config.showTranslation && line.translatedLyric && (
              <div className="smooth-trans">{line.translatedLyric}</div>
            )}
          </div>
        );
      })}
      <div className="smooth-lyrics-pad-bottom" />
    </div>
  );
};
