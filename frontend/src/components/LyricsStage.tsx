import React, { useEffect, useMemo, useRef } from 'react';
import { LyricPlayer, type LyricLine } from '@applemusic-like-lyrics/core';
import '@applemusic-like-lyrics/core/style.css';
import type { AppConfig, LyricDocumentDto, PlaybackSnapshot } from '../types';
import { SmoothLyricsView } from './SmoothLyricsView';

interface LyricsStageProps {
  config: AppConfig;
  playback: PlaybackSnapshot | null;
  lyrics: LyricDocumentDto | null;
}

/**
 * Dual-Mode Lyrics Stage (v1.1):
 *   - Mode A ("fluid"): @applemusic-like-lyrics/core DomLyricPlayer with 60/120fps interpolation
 *     P(t) = Position + (Now_UTC - LastUpdatedTime_UTC) + Offset_ms (default +200ms)
 *   - Mode B ("smooth"): Low-Load SmoothLyricsView (unmounts AMLL completely for minimal GPU/CPU load)
 */
export const LyricsStage: React.FC<LyricsStageProps> = ({ config, playback, lyrics }) => {
  const isFluid = config.animationMode !== 'smooth';
  const containerRef = useRef<HTMLDivElement | null>(null);
  const playerRef = useRef<LyricPlayer | null>(null);

  // High-precision playback anchor state using UTC anchorUnixMs (never frontend arrival drift)
  const clockRef = useRef({
    isPlaying: false,
    p0Ms: 0,
    anchorUnixMs: 0,
    durationMs: 0,
    offsetMs: 200,
    lastPushedMs: -1,
    pendingSeek: false,
  });

  // 1. Mount AMLL DomLyricPlayer ONLY in fluid mode so smooth mode has 0 AMLL overhead
  useEffect(() => {
    if (!isFluid) return;
    const host = containerRef.current;
    if (!host) return;

    const player = new LyricPlayer();
    player.setWordFadeWidth(0.5);
    player.setAlignAnchor('center');
    player.setAlignPosition(0.36);
    player.setEnableAutoSeekDetection(true);
    player.setEnableBlur(config.enableBlurDepth);
    player.setEnableSpring(config.enableSpring);
    player.setEnableScale(config.enableScale);

    const el = player.getElement();
    el.style.width = '100%';
    el.style.height = '100%';
    host.appendChild(el);
    playerRef.current = player;

    let rafId = 0;
    let lastFrameTime = performance.now();

    const tick = (nowPerf: number) => {
      const delta = Math.min(64, Math.max(0, nowPerf - lastFrameTime));
      lastFrameTime = nowPerf;

      const clk = clockRef.current;
      let currentMs = clk.p0Ms;
      if (clk.isPlaying && clk.anchorUnixMs > 0) {
        currentMs += Math.max(0, Date.now() - clk.anchorUnixMs);
        if (clk.durationMs > 0 && currentMs > clk.durationMs) {
          currentMs = clk.durationMs;
        }
      }
      const effectiveMs = Math.max(0, currentMs + clk.offsetMs);

      if (clk.pendingSeek || Math.abs(effectiveMs - clk.lastPushedMs) >= 1) {
        player.setCurrentTime(Math.round(effectiveMs), clk.pendingSeek);
        clk.lastPushedMs = effectiveMs;
        clk.pendingSeek = false;
      }

      player.update(delta);
      rafId = requestAnimationFrame(tick);
    };

    rafId = requestAnimationFrame(tick);

    return () => {
      cancelAnimationFrame(rafId);
      player.dispose();
      playerRef.current = null;
      host.innerHTML = '';
    };
  }, [isFluid]);

  // 2. Sync AMLL visual options
  useEffect(() => {
    const player = playerRef.current;
    if (!player) return;
    player.setEnableBlur(config.enableBlurDepth);
    player.setEnableSpring(config.enableSpring);
    player.setEnableScale(config.enableScale);
  }, [config.enableBlurDepth, config.enableSpring, config.enableScale, isFluid]);

  // 3. Sync UTC-calibrated playback anchor from Windows SMTC
  useEffect(() => {
    const player = playerRef.current;
    const clk = clockRef.current;

    if (!playback || !playback.hasSession) {
      clk.isPlaying = false;
      clk.p0Ms = 0;
      clk.anchorUnixMs = Date.now();
      player?.pause();
      return;
    }

    const nowEpoch = Date.now();
    const prevEstimate = clk.isPlaying && clk.anchorUnixMs > 0
      ? clk.p0Ms + Math.max(0, nowEpoch - clk.anchorUnixMs)
      : clk.p0Ms;
    const liveIncoming = playback.isPlaying
      ? playback.positionMs + Math.max(0, nowEpoch - playback.anchorUnixMs)
      : playback.positionMs;

    const isSeek = Math.abs(liveIncoming - prevEstimate) > 550;

    clk.p0Ms = Math.max(0, playback.positionMs);
    clk.anchorUnixMs = playback.anchorUnixMs;
    clk.durationMs = playback.durationMs || 0;
    clk.isPlaying = playback.isPlaying;
    if (isSeek) clk.pendingSeek = true;

    if (player) {
      if (playback.isPlaying) player.resume();
      else player.pause();
    }
  }, [playback, isFluid]);

  // 4. Sync global (+200ms default) + per-song timing offset
  useEffect(() => {
    const songKey = playback?.songKey || '';
    const songOffset = songKey ? config.songOffsetsMs[songKey] || 0 : 0;
    clockRef.current.offsetMs = config.globalOffsetMs + songOffset;
  }, [config.globalOffsetMs, config.songOffsetsMs, playback?.songKey]);

  // 5. Transform LyricDocumentDto -> AMLL LyricLine[]
  const amllLines: LyricLine[] = useMemo(() => {
    if (!lyrics || !lyrics.lines || lyrics.lines.length === 0) return [];

    return lyrics.lines
      .filter((l) => l.original && l.original.trim().length > 0)
      .map((l) => {
        const safeStart = Number.isFinite(l.startTime) ? Math.max(0, l.startTime) : 0;
        const safeEnd = Number.isFinite(l.endTime) ? Math.max(safeStart + 10, l.endTime) : safeStart + 3500;

        const words =
          l.words && l.words.length > 0
            ? l.words.map((w) => {
                const ws = Number.isFinite(w.startTime) ? Math.max(0, w.startTime) : safeStart;
                const we = Number.isFinite(w.endTime) ? Math.max(ws + 10, w.endTime) : Math.max(ws + 10, safeEnd);
                return { startTime: ws, endTime: we, word: w.word };
              })
            : [{ startTime: safeStart, endTime: safeEnd, word: l.original }];

        return {
          startTime: safeStart,
          endTime: safeEnd,
          words,
          translatedLyric: config.showRomaji && l.romanLyric ? l.romanLyric : '',
          romanLyric: config.showTranslation && l.translatedLyric ? l.translatedLyric : '',
          isBG: !!l.isBG,
          isDuet: !!l.isDuet,
        };
      });
  }, [lyrics, config.showRomaji, config.showTranslation]);

  useEffect(() => {
    if (!isFluid) return;
    const player = playerRef.current;
    if (!player) return;

    const clk = clockRef.current;
    const nowPos = clk.isPlaying && clk.anchorUnixMs > 0
      ? clk.p0Ms + Math.max(0, Date.now() - clk.anchorUnixMs)
      : clk.p0Ms;
    const initialTime = Math.max(0, Math.round(nowPos + clk.offsetMs));

    try {
      player.setLyricLines(amllLines, initialTime);
      player.update(0);
    } catch (err) {
      console.error('[LyricsStage] setLyricLines failed:', err);
    }
  }, [amllLines, isFluid]);

  const hasLyrics = amllLines.length > 0;

  return (
    <div
      className={`lyrics-stage align-${config.textAlign} backdrop-${config.backdropStyle} anim-${config.animationMode}`}
      style={
        {
          '--amll-lp-font-size': `${config.fontSize}px`,
          '--shadow-alpha': Math.min(1, config.textShadowIntensity * 0.82),
          '--shadow-blur': `${Math.round(config.textShadowIntensity * 14)}px`,
          '--shadow-spread': `${Math.round(config.textShadowIntensity * 4)}px`,
        } as React.CSSProperties
      }
    >
      {isFluid ? (
        <div ref={containerRef} className="amll-mount" style={{ opacity: hasLyrics ? 1 : 0 }} />
      ) : (
        <SmoothLyricsView config={config} playback={playback} lyrics={lyrics} />
      )}

      {!hasLyrics && (
        <div className="empty-stage">
          {playback?.hasSession && playback.title ? (
            <>
              <div className="empty-song">{playback.title}</div>
              <div className="empty-artist">{playback.artist}</div>
              <div className="empty-status">{lyrics?.statusMessage || '正在并发检索歌词与译文…'}</div>
            </>
          ) : (
            <>
              <div className="empty-song">Apple Music 桌面歌词</div>
              <div className="empty-status">请在 Windows 版 Apple Music 中开始播放音乐</div>
            </>
          )}
        </div>
      )}
    </div>
  );
};
