import React, { useEffect, useMemo, useRef, useState } from 'react';
import type { AppConfig, LyricDocumentDto, PlaybackSnapshot } from '../types';

interface SmoothLyricsViewProps {
  config: AppConfig;
  effectiveAlign: 'left' | 'center' | 'right';
  alignMode: 'auto' | 'fixed';
  playback: PlaybackSnapshot | null;
  lyrics: LyricDocumentDto | null;
  revealCounter?: number;
}

interface SmoothState {
  activeSet: number[];
  anchorIndex: number;
  pastBeforeIndex: number;
}

/**
 * v1.2 Low-Load Smooth Switching (正常平稳切换 / 无跳动低负载模式):
 * - Supports MULTI-LINE CONCURRENT ACTIVATION (Section 2.3.1): all overlapping main & sub/x-bg
 *   lines satisfying line.startTime <= nowMs <= line.endTime stay simultaneously active!
 * - Zero filter:blur, zero spring bounce, bright readable active sub-lyrics (opacity 0.84).
 */
export const SmoothLyricsView: React.FC<SmoothLyricsViewProps> = ({
  config,
  effectiveAlign,
  alignMode,
  playback,
  lyrics,
  revealCounter = 0,
}) => {
  const lines = useMemo(
    () => (lyrics?.lines || []).filter((l) => l.original && l.original.trim().length > 0),
    [lyrics]
  );

  const [state, setState] = useState<SmoothState>({
    activeSet: [],
    anchorIndex: -1,
    pastBeforeIndex: 0,
  });
  const containerRef = useRef<HTMLDivElement | null>(null);
  const lineRefs = useRef<(HTMLDivElement | null)[]>([]);

  const songKey = playback?.songKey || '';
  const totalOffsetMs = config.globalOffsetMs + (songKey ? config.songOffsetsMs[songKey] || 0 : 0);

  useEffect(() => {
    if (lines.length === 0) {
      setState({ activeSet: [], anchorIndex: -1, pastBeforeIndex: 0 });
      return;
    }

    const computeState = (): SmoothState => {
      if (!playback || !playback.hasSession) {
        return { activeSet: [], anchorIndex: -1, pastBeforeIndex: 0 };
      }
      const elapsed = playback.isPlaying ? Math.max(0, Date.now() - playback.anchorUnixMs) : 0;
      const nowMs = Math.max(0, playback.positionMs + elapsed + totalOffsetMs);

      const active: number[] = [];
      let lastStartedMain = -1;
      let lastStartedAny = -1;

      for (let i = 0; i < lines.length; i++) {
        const ln = lines[i];
        const end = ln.endTime > ln.startTime ? ln.endTime : ln.startTime + 4000;
        if (ln.startTime <= nowMs) {
          lastStartedAny = i;
          if (!ln.isBG) lastStartedMain = i;
          if (nowMs <= end) {
            active.push(i);
          }
        }
      }

      // During brief inter-line gaps (< 3s), keep the most recently sung main line highlighted
      if (active.length === 0 && lastStartedMain >= 0) {
        const ln = lines[lastStartedMain];
        if (nowMs - ln.endTime < 3000) {
          active.push(lastStartedMain);
        }
      }

      const primaryActiveMain = active.find((idx) => !lines[idx].isBG);
      const anchor =
        primaryActiveMain !== undefined
          ? primaryActiveMain
          : active.length > 0
            ? active[0]
            : lastStartedMain >= 0
              ? lastStartedMain
              : lastStartedAny >= 0
                ? lastStartedAny
                : 0; // Intro: anchor clearly on line 1 (index 0)

      const pastBefore = active.length > 0 ? active[0] : Math.max(0, lastStartedAny + 1);
      return { activeSet: active, anchorIndex: anchor, pastBeforeIndex: pastBefore };
    };

    const updateIfChanged = () => {
      const next = computeState();
      setState((prev) => {
        if (
          prev.anchorIndex === next.anchorIndex &&
          prev.pastBeforeIndex === next.pastBeforeIndex &&
          prev.activeSet.length === next.activeSet.length &&
          prev.activeSet.every((v, i) => v === next.activeSet[i])
        ) {
          return prev;
        }
        return next;
      });
    };

    updateIfChanged();
    if (!playback?.isPlaying) return;

    const id = window.setInterval(updateIfChanged, 80);
    return () => window.clearInterval(id);
  }, [lines, playback, totalOffsetMs]);

  useEffect(() => {
    const container = containerRef.current;
    if (!container) return;

    const scrollToCenteredAnchor = (behavior: ScrollBehavior) => {
      if (state.anchorIndex < 0) {
        container.scrollTo({ top: 0, behavior });
        return;
      }
      const targetEl = lineRefs.current[state.anchorIndex];
      if (!targetEl) return;

      // v1.4 Strict 50% vertical centering (Section 2.3.1):
      // targetY = activeLine.offsetTop + activeLine.offsetHeight / 2 - lyricsViewport.clientHeight * 0.5
      const targetTop = Math.max(
        0,
        targetEl.offsetTop + targetEl.offsetHeight / 2 - container.clientHeight * 0.5
      );
      container.scrollTo({ top: targetTop, behavior });
    };

    scrollToCenteredAnchor(revealCounter > 0 ? 'auto' : 'smooth');

    const ro = new ResizeObserver(() => scrollToCenteredAnchor('auto'));
    ro.observe(container);
    return () => ro.disconnect();
  }, [state.anchorIndex, lines, revealCounter]);

  if (lines.length === 0) {
    return null;
  }

  const activeLookup = new Set(state.activeSet);

  return (
    <div ref={containerRef} className={`smooth-lyrics-scroll align-${effectiveAlign} align-mode-${alignMode}`}>
      <div className="smooth-lyrics-pad-top" />
      {lines.map((line, idx) => {
        const isActive = activeLookup.has(idx);
        const isPast = !isActive && idx < state.pastBeforeIndex;
        const isSub = line.isBG || line.isDuet;
        return (
          <div
            key={`${line.key}-${idx}`}
            ref={(el) => {
              lineRefs.current[idx] = el;
            }}
            className={`smooth-line ${isActive ? 'is-active' : isPast ? 'is-past' : 'is-upcoming'} ${
              isSub ? 'is-sub' : 'is-main'
            } ${line.isBG ? 'is-bg' : ''}`}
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
