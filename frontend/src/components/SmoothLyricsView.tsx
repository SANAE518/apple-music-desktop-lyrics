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
  forceInstantScroll: boolean;
}

/**
 * v1.6.1 Low-Load Smooth Switching (Fix #5 + #8 + #10):
 * - Preserves FULL AMLL / Apple Official word-by-word progressive sweep coloring!
 * - Zero spring bounce, zero vertical micro-lift, zero depth-of-field blur (ultra-low GPU cost).
 * - Supports multi-line concurrent activation, 60Hz/120Hz cadence, and instant replay/back-seek reset.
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
    forceInstantScroll: true,
  });

  const containerRef = useRef<HTMLDivElement | null>(null);
  const lineRefs = useRef<(HTMLDivElement | null)[]>([]);
  const wordSpanRefs = useRef<(HTMLSpanElement | null)[][]>([]);
  const prevNowMsRef = useRef<number>(-1);
  const prevSongKeyRef = useRef<string>('');
  const frameRateRef = useRef<60 | 120>(config.frameRateMode === 120 ? 120 : 60);
  frameRateRef.current = config.frameRateMode === 120 ? 120 : 60;

  const songKey = playback?.songKey || '';
  const totalOffsetMs = config.globalOffsetMs + (songKey ? config.songOffsetsMs[songKey] || 0 : 0);

  // Reset DOM ref arrays whenever lines change
  wordSpanRefs.current.length = lines.length;
  lineRefs.current.length = lines.length;

  useEffect(() => {
    if (lines.length === 0) {
      prevNowMsRef.current = -1;
      setState({ activeSet: [], anchorIndex: -1, pastBeforeIndex: 0, forceInstantScroll: true });
      return;
    }

    const driveWordSweeps = (nowMs: number, activeSet: number[], isHighRefresh: boolean) => {
      const activeLookup = new Set(activeSet);
      const halfFeather = 10;

      for (let i = 0; i < lines.length; i++) {
        const ln = lines[i];
        const hasWords = Boolean(ln.words && ln.words.length > 1);
        if (!hasWords) continue;

        const spans = wordSpanRefs.current[i];
        if (!spans || spans.length === 0) continue;

        const isActive = activeLookup.has(i);
        const litAlpha = ln.isBG ? 0.86 : 0.98;
        const dimAlpha = ln.isBG ? 0.36 : 0.42;

        if (!isActive) {
          for (let wIdx = 0; wIdx < spans.length; wIdx++) {
            const el = spans[wIdx];
            if (!el) continue;
            if (el.dataset.swState !== 'idle') {
              el.dataset.swState = 'idle';
              el.dataset.swKey = '';
              el.style.color = '';
              el.style.backgroundImage = '';
              el.style.backgroundClip = '';
              el.style.webkitBackgroundClip = '';
              el.style.webkitTextFillColor = '';
            }
          }
          continue;
        }

        for (let wIdx = 0; wIdx < ln.words.length; wIdx++) {
          const w = ln.words[wIdx];
          const el = spans[wIdx];
          if (!el) continue;

          const safeDur = Math.max(1, w.endTime - w.startTime);
          let p = 0;
          if (nowMs < w.startTime) p = 0;
          else if (nowMs > w.endTime) p = 1;
          else p = Math.max(0, Math.min(1, (nowMs - w.startTime) / safeDur));

          if (p <= 0) {
            if (el.dataset.swState !== 'unsung') {
              el.dataset.swState = 'unsung';
              el.dataset.swKey = '';
              el.style.backgroundImage = 'none';
              el.style.backgroundClip = '';
              el.style.webkitBackgroundClip = '';
              el.style.webkitTextFillColor = '';
              el.style.color = `rgba(255, 255, 255, ${dimAlpha})`;
            }
          } else if (p >= 1) {
            if (el.dataset.swState !== 'done') {
              el.dataset.swState = 'done';
              el.dataset.swKey = '';
              el.style.backgroundImage = 'none';
              el.style.backgroundClip = '';
              el.style.webkitBackgroundClip = '';
              el.style.webkitTextFillColor = '';
              el.style.color = `rgba(255, 255, 255, ${litAlpha})`;
            }
          } else {
            const center = -halfFeather + p * (100 + halfFeather * 2);
            const quant = isHighRefresh ? 4 : 2;
            const qCenter = Math.round(center * quant) / quant;
            const key = `${qCenter}:${litAlpha}:${dimAlpha}`;
            if (el.dataset.swState !== 'sweep' || el.dataset.swKey !== key) {
              const s1 = (qCenter - halfFeather).toFixed(2);
              const s2 = (qCenter + halfFeather).toFixed(2);
              el.dataset.swState = 'sweep';
              el.dataset.swKey = key;
              el.style.color = 'transparent';
              el.style.backgroundImage = `linear-gradient(90deg, rgba(255, 255, 255, ${litAlpha}) ${s1}%, rgba(255, 255, 255, ${dimAlpha}) ${s2}%)`;
              el.style.backgroundClip = 'text';
              el.style.webkitBackgroundClip = 'text';
              el.style.webkitTextFillColor = 'transparent';
            }
          }
        }
      }
    };

    const evaluateFrame = () => {
      if (!playback || !playback.hasSession) {
        prevNowMsRef.current = -1;
        setState((prev) =>
          prev.anchorIndex === -1 && prev.activeSet.length === 0
            ? prev
            : { activeSet: [], anchorIndex: -1, pastBeforeIndex: 0, forceInstantScroll: true }
        );
        return;
      }

      const elapsed = playback.isPlaying ? Math.max(0, Date.now() - playback.anchorUnixMs) : 0;
      const nowMs = Math.max(0, playback.positionMs + elapsed + totalOffsetMs);

      const isTrackChanged = playback.songKey !== prevSongKeyRef.current;
      const isBackwardReplay =
        !isTrackChanged &&
        prevNowMsRef.current >= 0 &&
        (nowMs + 1400 < prevNowMsRef.current || (prevNowMsRef.current > 3000 && nowMs <= 1500));
      const shouldInstantScroll = isTrackChanged || isBackwardReplay || Boolean(playback.isSeek);

      prevSongKeyRef.current = playback.songKey;
      prevNowMsRef.current = nowMs;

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
                : 0;

      const pastBefore = active.length > 0 ? active[0] : Math.max(0, lastStartedAny + 1);

      driveWordSweeps(nowMs, active, frameRateRef.current === 120);

      setState((prev) => {
        if (
          !shouldInstantScroll &&
          prev.anchorIndex === anchor &&
          prev.pastBeforeIndex === pastBefore &&
          prev.activeSet.length === active.length &&
          prev.activeSet.every((v, idx) => v === active[idx])
        ) {
          return prev;
        }
        return {
          activeSet: active,
          anchorIndex: anchor,
          pastBeforeIndex: pastBefore,
          forceInstantScroll: shouldInstantScroll,
        };
      });
    };

    evaluateFrame();
    if (!playback?.isPlaying) return;

    let rafId = 0;
    let lastTick = performance.now();
    const tick = (nowPerf: number) => {
      const minIntervalMs = frameRateRef.current === 120 ? 0 : 15.8;
      if (minIntervalMs > 0 && nowPerf - lastTick < minIntervalMs) {
        rafId = requestAnimationFrame(tick);
        return;
      }
      lastTick = nowPerf;
      evaluateFrame();
      rafId = requestAnimationFrame(tick);
    };
    rafId = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(rafId);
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

      const targetTop = Math.max(
        0,
        targetEl.offsetTop + targetEl.offsetHeight / 2 - container.clientHeight * 0.5
      );
      container.scrollTo({ top: targetTop, behavior });
    };

    scrollToCenteredAnchor(revealCounter > 0 || state.forceInstantScroll ? 'auto' : 'smooth');

    const ro = new ResizeObserver(() => scrollToCenteredAnchor('auto'));
    ro.observe(container);
    return () => ro.disconnect();
  }, [state.anchorIndex, state.forceInstantScroll, lines, revealCounter]);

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
        const hasWordTiming = Boolean(line.words && line.words.length > 1);

        if (hasWordTiming && !wordSpanRefs.current[idx]) {
          wordSpanRefs.current[idx] = [];
        }

        return (
          <div
            key={`${line.key}-${idx}`}
            ref={(el) => {
              lineRefs.current[idx] = el;
            }}
            className={`smooth-line ${isActive ? 'is-active' : isPast ? 'is-past' : 'is-upcoming'} ${
              isSub ? 'is-sub' : 'is-main'
            } ${line.isBG ? 'is-bg' : ''} ${hasWordTiming ? 'has-word-timing' : ''}`}
          >
            <div className="smooth-original">
              {hasWordTiming
                ? line.words.map((w, wIdx) => (
                    <span
                      key={`${w.startTime}-${wIdx}`}
                      className="smooth-word"
                      ref={(el) => {
                        if (!wordSpanRefs.current[idx]) wordSpanRefs.current[idx] = [];
                        wordSpanRefs.current[idx][wIdx] = el;
                      }}
                    >
                      {w.word}
                    </span>
                  ))
                : line.original}
            </div>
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
