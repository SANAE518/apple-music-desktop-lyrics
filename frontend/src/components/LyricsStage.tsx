import React, { useEffect, useMemo, useRef } from 'react';
import { LyricPlayer, type LyricLine } from '@applemusic-like-lyrics/core';
import '@applemusic-like-lyrics/core/style.css';
import {
  resolveEffectiveAlign,
  type AppConfig,
  type LyricDocumentDto,
  type PlaybackSnapshot,
} from '../types';
import { SmoothLyricsView } from './SmoothLyricsView';

interface LyricsStageProps {
  config: AppConfig;
  playback: PlaybackSnapshot | null;
  lyrics: LyricDocumentDto | null;
}

/**
 * Dual-Mode Lyrics Stage (v1.2):
 *   - Disables AMLL's oversensitive AutoSeekDetection & enforces strict monotonic clock advancement
 *     with smooth rate-slewing during continuous playback so interlude dots (...) NEVER flicker!
 *   - Supports automatic screen-side mirror alignment:
 *       Left half  -> Main left, Sub/BG/Duet right
 *       Right half -> Main right, Sub/BG/Duet left
 */
export const LyricsStage: React.FC<LyricsStageProps> = ({ config, playback, lyrics }) => {
  const isFluid = config.animationMode !== 'smooth';
  const effectiveAlign = resolveEffectiveAlign(config);
  const containerRef = useRef<HTMLDivElement | null>(null);
  const playerRef = useRef<LyricPlayer | null>(null);

  // Smooth, strictly-monotonic internal clock driven by SMTC anchors
  const clockRef = useRef({
    songKey: '',
    isPlaying: false,
    // Running display clock (ms, excluding user offset)
    displayPosMs: 0,
    // Target anchor from SMTC
    targetP0Ms: 0,
    targetAnchorUnixMs: 0,
    durationMs: 0,
    offsetMs: 0,
    lastPushedMs: -1,
    pendingSeek: false,
  });

  // 1. Mount AMLL DomLyricPlayer ONLY in fluid mode
  useEffect(() => {
    if (!isFluid) return;
    const host = containerRef.current;
    if (!host) return;

    const player = new LyricPlayer();
    player.setWordFadeWidth(0.5);
    player.setAlignAnchor('center');
    player.setAlignPosition(0.36);
    // CRITICAL v1.2 FIX: Disable AMLL's auto-seek heuristic so tiny timer/IPC variance
    // never triggers false LayoutReason.Seek (resetInterlude: true) and interlude dot flickering!
    player.setEnableAutoSeekDetection(false);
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

      if (clk.isPlaying && clk.targetAnchorUnixMs > 0) {
        const targetNow = clk.targetP0Ms + Math.max(0, Date.now() - clk.targetAnchorUnixMs);

        if (clk.pendingSeek) {
          clk.displayPosMs = targetNow;
        } else {
          // Advance display clock smoothly while gently slewing toward targetNow without EVER stepping backward
          const error = targetNow - clk.displayPosMs;
          let step = delta;
          if (Math.abs(error) > 25) {
            // Slew smoothly: speed up up to +15% if behind, slow down to 85% if ahead (strictly >= 0!)
            const rate = Math.max(0.85, Math.min(1.15, 1 + error / 900));
            step = delta * rate;
          }
          clk.displayPosMs = Math.max(0, clk.displayPosMs + step);
        }

        if (clk.durationMs > 0 && clk.displayPosMs > clk.durationMs) {
          clk.displayPosMs = clk.durationMs;
        }
      }

      let effectiveMs = Math.max(0, clk.displayPosMs + clk.offsetMs);

      // Strict monotonic guard during continuous playback: never push a backward timestamp to AMLL
      // unless this is a genuine seek/offset adjustment (backward push unconditionally resets AMLL interludes!).
      if (!clk.pendingSeek && clk.isPlaying && clk.lastPushedMs >= 0 && effectiveMs < clk.lastPushedMs) {
        effectiveMs = clk.lastPushedMs;
      }

      const roundedMs = Math.round(effectiveMs);
      if (clk.pendingSeek || Math.abs(roundedMs - clk.lastPushedMs) >= 1) {
        player.setCurrentTime(roundedMs, clk.pendingSeek);
        clk.lastPushedMs = roundedMs;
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

  // 3. Sync playback anchor from Windows SMTC AppleMusicClock
  useEffect(() => {
    const player = playerRef.current;
    const clk = clockRef.current;

    if (!playback || !playback.hasSession) {
      clk.isPlaying = false;
      clk.displayPosMs = 0;
      clk.targetP0Ms = 0;
      clk.targetAnchorUnixMs = Date.now();
      clk.songKey = '';
      player?.pause();
      return;
    }

    const nowEpoch = Date.now();
    const liveIncoming = playback.isPlaying
      ? Math.max(0, playback.positionMs + Math.max(0, nowEpoch - playback.anchorUnixMs))
      : Math.max(0, playback.positionMs);

    const isTrackSwitch = playback.songKey !== clk.songKey;
    const jumpMs = Math.abs(liveIncoming - clk.displayPosMs);
    const isGenuineSeek = isTrackSwitch || !!playback.isSeek || jumpMs > 1400 || clk.lastPushedMs < 0;

    clk.songKey = playback.songKey;
    clk.targetP0Ms = Math.max(0, playback.positionMs);
    clk.targetAnchorUnixMs = playback.anchorUnixMs;
    clk.durationMs = playback.durationMs || 0;
    clk.isPlaying = playback.isPlaying;

    if (isGenuineSeek) {
      clk.displayPosMs = liveIncoming;
      clk.pendingSeek = true;
    } else if (!playback.isPlaying) {
      clk.displayPosMs = liveIncoming;
    }

    if (player) {
      if (playback.isPlaying) player.resume();
      else player.pause();
    }
  }, [playback, isFluid]);

  // 4. Sync user global + per-song timing offset (trigger gentle seek only when user actively changes offset)
  useEffect(() => {
    const songKey = playback?.songKey || '';
    const songOffset = songKey ? config.songOffsetsMs[songKey] || 0 : 0;
    const nextOffset = config.globalOffsetMs + songOffset;
    if (clockRef.current.offsetMs !== nextOffset) {
      clockRef.current.offsetMs = nextOffset;
      clockRef.current.pendingSeek = true;
    }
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
    const initialTime = Math.max(0, Math.round(clk.displayPosMs + clk.offsetMs));

    try {
      player.setLyricLines(amllLines, initialTime);
      clk.lastPushedMs = initialTime;
      clk.pendingSeek = false;
      player.update(0);
    } catch (err) {
      console.error('[LyricsStage] setLyricLines failed:', err);
    }
  }, [amllLines, isFluid]);

  const hasLyrics = amllLines.length > 0;

  return (
    <div
      className={`lyrics-stage align-${effectiveAlign} backdrop-${config.backdropStyle} anim-${config.animationMode}`}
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
        <SmoothLyricsView config={config} effectiveAlign={effectiveAlign} playback={playback} lyrics={lyrics} />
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
