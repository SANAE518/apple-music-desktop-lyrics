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

interface InternalAmllWord {
  startTime: number;
  endTime: number;
  word: string;
  width: number;
  height: number;
  padding: number;
  shouldEmphasize?: boolean;
  mainElement?: HTMLElement;
  subElements?: HTMLElement[];
  elementAnimations?: Animation[];
}

interface InternalAmllLineEl {
  element: HTMLElement;
  lyricLine: LyricLine;
  splittedWords: InternalAmllWord[];
}

interface InternalAmllGroup {
  element: HTMLElement;
  isActive: boolean;
  mainLine?: InternalAmllLineEl;
  bgLine?: InternalAmllLineEl;
}

/**
 * Patches AMLL's static `LyricLineBase.shouldEmphasize` to always return `false`.
 * AMLL triggers emphasize mode on any CJK word >= 1000ms (e.g., sustained "穷" / "黑"),
 * wrapping it in nested `.FmKaba_emphasize > span` elements and attaching `emphasize-word-*`
 * Web Animations (`composite: "replace"` on `textShadow`, scale/float distortion) that
 * `LyricLineEl.enable()` re-plays whenever the line becomes active. Disabling it at the class
 * level ensures EVERY word shares the exact same flat DOM structure and smooth float baseline.
 */
function disableAmllEmphasize(player: LyricPlayer): void {
  const internalPlayer = player as unknown as { currentLyricGroups?: InternalAmllGroup[] };
  let groups = internalPlayer.currentLyricGroups;
  let probed = false;

  if (!groups || groups.length === 0) {
    try {
      player.setLyricLines(
        [
          {
            startTime: 0,
            endTime: 10,
            words: [{ startTime: 0, endTime: 10, word: ' ' }],
            translatedLyric: '',
            romanLyric: '',
            isBG: false,
            isDuet: false,
          },
        ],
        0
      );
      groups = internalPlayer.currentLyricGroups;
      probed = true;
    } catch {
      // Ignore probe failure
    }
  }

  const lineCtor = groups?.[0]?.mainLine?.constructor;
  const baseCtor = lineCtor ? (Object.getPrototypeOf(lineCtor) as { shouldEmphasize?: () => boolean } | null) : null;
  if (baseCtor && typeof baseCtor.shouldEmphasize === 'function') {
    baseCtor.shouldEmphasize = () => false;
  }

  if (probed) {
    try {
      player.setLyricLines([], 0);
    } catch {
      // Ignore probe cleanup failure
    }
  }
}

/**
 * Defense-in-depth sanitizer: if any `.FmKaba_emphasize` element or `emphasize-word*` Web Animation
 * ever slips through, cancel AND permanently remove it from `w.elementAnimations` so AMLL's
 * `LyricLineEl.enable()` / `resume()` can NEVER re-play it, and flatten nested char spans.
 */
function purgeEmphasizeArtifacts(w: InternalAmllWord, el: HTMLElement): void {
  if (w.elementAnimations && w.elementAnimations.length > 0) {
    for (let j = w.elementAnimations.length - 1; j >= 0; j--) {
      const anim = w.elementAnimations[j];
      if (anim && anim.id && anim.id.includes('emphasize')) {
        try {
          anim.cancel();
        } catch {
          // Ignore already-canceled animations
        }
        w.elementAnimations.splice(j, 1);
      }
    }
  }

  if (w.shouldEmphasize || el.classList.contains('FmKaba_emphasize')) {
    w.shouldEmphasize = false;
    el.classList.remove('FmKaba_emphasize');
    if (typeof el.getAnimations === 'function') {
      const activeAnims = el.getAnimations({ subtree: true });
      for (let j = 0; j < activeAnims.length; j++) {
        if (activeAnims[j].id && activeAnims[j].id.includes('emphasize')) {
          try {
            activeAnims[j].cancel();
          } catch {
            // Ignore already-canceled animations
          }
        }
      }
    }
    if (w.subElements && w.subElements.length > 0) {
      el.textContent = w.word.trim();
      w.subElements = [];
    }
  }
}

/**
 * v1.2.2 Deterministic Concurrent Word-Progress & Uniform Dimming Driver:
 *   1. Fixes Fig 1 (top/bottom far-away lines turning bright white):
 *      Never overwrites inactive lines with hardcoded alpha=1 masks; clears inline word styles when
 *      !isSinging so AMLL's brightness window & CSS uniform dimming keep EVERY inactive line consistently dim.
 *   2. Fixes sustained >=1000ms single-character bug ("穷", "黑"):
 *      - `LyricLineBase.shouldEmphasize` is disabled at mount AND `purgeEmphasizeArtifacts` permanently
 *        strips any emphasize animation from `w.elementAnimations`.
 *      - Guards against AMLL `CalcMaskAnimator.apply()` stomping inline `maskImage` on ResizeObserver.
 *      - Uses unscaled `el.clientWidth` / `el.clientHeight` (immune to `.FmKaba_lyricLine` scale(0.97)).
 *      - Clean 3-state wipe:
 *          p <= 0:    maskImage='none', opacity=dimAlpha (clean uniform dim)
 *          0 < p < 1: smooth soft-edge horizontal gradient mask sweeping 0% -> 100%
 *          p >= 1:    maskImage='none', opacity='1' (100% crisp solid white)
 *   3. Drives mainLine & bgLine concurrently with soft non-clipped multi-layer text-shadow glow
 *      that preserves the full black readability shadow contour at all times.
 */
function driveLineWordsConcurrent(
  lineEl: InternalAmllLineEl | undefined,
  currentMs: number,
  groupIsActive: boolean,
  isSubLine: boolean
): void {
  if (!lineEl || !lineEl.element || !lineEl.element.isConnected) return;
  const words = lineEl.splittedWords;
  if (!words || words.length === 0) return;

  let firstStart = Infinity;
  let lastEnd = -Infinity;
  for (let i = 0; i < words.length; i++) {
    if (words[i].startTime < firstStart) firstStart = words[i].startTime;
    if (words[i].endTime > lastEnd) lastEnd = words[i].endTime;
  }
  if (!Number.isFinite(firstStart) || !Number.isFinite(lastEnd)) return;

  const isOwnWindow = currentMs >= firstStart - 80 && currentMs <= lastEnd + 320;
  const isSinging = groupIsActive || isOwnWindow;

  lineEl.element.classList.toggle('v12-line-singing', isOwnWindow);

  // Strip emphasize animations & CalcMaskAnimator inline masks whenever AMLL re-applies them
  if (!isSinging) {
    const wasDriven = lineEl.element.dataset.v12Driven === '1';
    const needsClean = lineEl.element.dataset.v12Init !== '1' || wasDriven || words[0].mainElement?.style.maskImage !== 'none';
    if (!needsClean) return;

    lineEl.element.dataset.v12Init = '1';
    lineEl.element.dataset.v12Driven = '0';
    for (let i = 0; i < words.length; i++) {
      const el = words[i].mainElement;
      if (!el) continue;
      purgeEmphasizeArtifacts(words[i], el);
      if (el.dataset.v12State !== 'idle' || el.style.maskImage !== 'none') {
        el.dataset.v12State = 'idle';
        el.dataset.v12Glow = '0';
        el.dataset.v12Pos = '';
        el.dataset.v12MaskGrad = '';
        el.style.maskImage = 'none';
        el.style.webkitMaskImage = 'none';
        el.style.maskPosition = '';
        el.style.webkitMaskPosition = '';
        el.style.maskSize = '';
        el.style.webkitMaskSize = '';
        el.style.opacity = '';
        el.style.textShadow = '';
      }
    }
    return;
  }

  lineEl.element.dataset.v12Init = '1';
  lineEl.element.dataset.v12Driven = '1';
  const dimAlpha = isSubLine ? 0.46 : 0.40;
  const glowScale = isSubLine ? 0.78 : 1.0;

  for (let i = 0; i < words.length; i++) {
    const w = words[i];
    const el = w.mainElement;
    if (!el) continue;
    purgeEmphasizeArtifacts(w, el);

    const dur = Math.max(1, w.endTime - w.startTime);
    const p = Math.max(0, Math.min(1, (currentMs - w.startTime) / dur));

    if (p <= 0) {
      // Unsung word in active line: crisp uniform dim without any mask seam
      if (el.dataset.v12State !== 'unsung' || el.style.maskImage !== 'none') {
        el.dataset.v12State = 'unsung';
        el.dataset.v12Pos = '';
        el.dataset.v12MaskGrad = '';
        el.style.maskImage = 'none';
        el.style.webkitMaskImage = 'none';
        el.style.maskPosition = '';
        el.style.webkitMaskPosition = '';
        el.style.opacity = String(dimAlpha);
      }
    } else if (p >= 1) {
      // Fully sung word: completely unmasked 100% solid white (ZERO chance of half-lit or clip!)
      if (el.dataset.v12State !== 'done' || el.style.maskImage !== 'none') {
        el.dataset.v12State = 'done';
        el.dataset.v12Pos = '';
        el.dataset.v12MaskGrad = '';
        el.style.maskImage = 'none';
        el.style.webkitMaskImage = 'none';
        el.style.maskPosition = '';
        el.style.webkitMaskPosition = '';
        el.style.opacity = '1';
      }
    } else {
      // Actively wiping word (0 < p < 1): smooth soft-edge horizontal gradient using UNSCALED clientWidth/clientHeight
      const clientW = el.clientWidth;
      const clientH = el.clientHeight;
      let pad = w.padding;
      let textW = w.width;
      let textH = w.height;
      const sizeKey = `${clientW}x${clientH}`;
      if (clientW > 0 && (textW <= 0 || textH <= 0 || el.dataset.v12SizeKey !== sizeKey)) {
        const cs = getComputedStyle(el);
        pad = Number.parseFloat(cs.paddingLeft) || 0;
        textW = Math.max(4, clientW - pad * 2);
        textH = Math.max(12, clientH - pad * 2);
        w.padding = pad;
        w.width = textW;
        w.height = textH;
        el.dataset.v12SizeKey = sizeKey;
      }

      const elW = Math.max(4, textW + pad * 2);
      const fadeW = Math.max(6, Math.min(textH * 0.42, textW * 0.65));
      const geomKey = `${Math.round(elW)}:${Math.round(fadeW)}:${dimAlpha}`;
      const expectedGrad = el.dataset.v12MaskGrad || '';
      const maskStomped = !expectedGrad || el.style.maskImage !== expectedGrad;

      if (el.dataset.v12State !== 'wiping' || el.dataset.v12MaskKey !== geomKey || maskStomped) {
        const totalAspect = 2 + fadeW / Math.max(1, elW);
        const halfFadePct = ((fadeW / Math.max(1, elW)) / totalAspect) * 50;
        const leftPct = (50 - halfFadePct).toFixed(2);
        const rightPct = (50 + halfFadePct).toFixed(2);
        const grad = `linear-gradient(to right, rgb(0 0 0 / 1) ${leftPct}%, rgb(0 0 0 / ${dimAlpha}) ${rightPct}%)`;
        const sizeStr = `${(totalAspect * 100).toFixed(2)}% 100%`;
        el.style.opacity = '1';
        el.style.maskImage = grad;
        el.style.webkitMaskImage = grad;
        el.style.maskRepeat = 'no-repeat';
        el.style.webkitMaskRepeat = 'no-repeat';
        el.style.maskSize = sizeStr;
        el.style.webkitMaskSize = sizeStr;
        el.dataset.v12MaskKey = geomKey;
        el.dataset.v12MaskGrad = el.style.maskImage;
        el.dataset.v12State = 'wiping';
        el.dataset.v12Pos = '';
      }

      const pos0 = pad - elW - fadeW;
      const pos1 = -pad;
      const posPx = pos0 + p * (pos1 - pos0);
      const posStr = `${posPx.toFixed(1)}px 0px`;
      if (el.dataset.v12Pos !== posStr) {
        el.style.maskPosition = posStr;
        el.style.webkitMaskPosition = posStr;
        el.dataset.v12Pos = posStr;
      }
    }

    // Soft non-clipped multi-layer text-shadow glow preserving full dark readability contour
    let g = 0;
    if (isOwnWindow && p > 0) {
      if (p < 1) {
        g = Math.sin(p * Math.PI * 0.5);
      } else {
        const afterMs = Math.max(0, currentMs - w.endTime);
        g = Math.max(0.42, 1.0 - afterMs / 1200);
      }
      g *= glowScale;
    }

    const qGlow = Math.round(g * 20);
    const glowKey = String(qGlow);
    if (el.dataset.v12Glow !== glowKey) {
      el.dataset.v12Glow = glowKey;
      if (qGlow <= 0) {
        el.style.textShadow = '';
      } else {
        const gf = qGlow / 20;
        const a1 = (0.30 * gf).toFixed(3);
        const a2 = (0.12 * gf).toFixed(3);
        el.style.textShadow =
          `0 0 8px rgba(255,255,255,${a1}), ` +
          `0 0 18px rgba(255,255,255,${a2}), ` +
          `0 2px var(--shadow-blur) rgba(0,0,0,var(--shadow-alpha)), ` +
          `0 0 var(--shadow-spread) rgba(0,0,0,calc(var(--shadow-alpha) * 0.78))`;
      }
    }
  }
}

export const LyricsStage: React.FC<LyricsStageProps> = ({ config, playback, lyrics }) => {
  const isFluid = config.animationMode !== 'smooth';
  const effectiveAlign = resolveEffectiveAlign(config);
  const containerRef = useRef<HTMLDivElement | null>(null);
  const playerRef = useRef<LyricPlayer | null>(null);

  const clockRef = useRef({
    songKey: '',
    isPlaying: false,
    displayPosMs: 0,
    targetP0Ms: 0,
    targetAnchorUnixMs: 0,
    durationMs: 0,
    offsetMs: 0,
    lastPushedMs: -1,
    pendingSeek: false,
  });

  useEffect(() => {
    if (!isFluid) return;
    const host = containerRef.current;
    if (!host) return;

    const player = new LyricPlayer();
    (player as unknown as { supportMaskImage: boolean }).supportMaskImage = false;
    if (typeof (player as unknown as { setLyricProcessConfig?: (cfg: Record<string, boolean>) => void }).setLyricProcessConfig === 'function') {
      (player as unknown as { setLyricProcessConfig: (cfg: Record<string, boolean>) => void }).setLyricProcessConfig({
        cleanUnintentionalOverlaps: false,
      });
    }
    player.setWordFadeWidth(0.45);
    player.setAlignAnchor('center');
    player.setAlignPosition(0.36);
    player.setEnableAutoSeekDetection(false);
    player.setEnableBlur(config.enableBlurDepth);
    player.setEnableSpring(config.enableSpring);
    player.setEnableScale(config.enableScale);

    const el = player.getElement();
    el.style.width = '100%';
    el.style.height = '100%';
    host.appendChild(el);
    disableAmllEmphasize(player);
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
          const error = targetNow - clk.displayPosMs;
          let step = delta;
          if (Math.abs(error) > 25) {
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

      const groups = (player as unknown as { currentLyricGroups?: InternalAmllGroup[] }).currentLyricGroups;
      if (groups && groups.length > 0) {
        for (let i = 0; i < groups.length; i++) {
          const grp = groups[i];
          if (!grp.element || !grp.element.isConnected) continue;
          driveLineWordsConcurrent(grp.mainLine, effectiveMs, grp.isActive, !!grp.mainLine?.lyricLine?.isDuet);
          if (grp.bgLine) {
            driveLineWordsConcurrent(grp.bgLine, effectiveMs, grp.isActive, true);
          }
        }
      }

      rafId = requestAnimationFrame(tick);
    };

    rafId = requestAnimationFrame(tick);

    return () => {
      cancelAnimationFrame(rafId);
      try {
        player.dispose();
      } catch {
        // Ignore cleanup errors
      }
      playerRef.current = null;
      host.innerHTML = '';
    };
  }, [isFluid]);

  useEffect(() => {
    const player = playerRef.current;
    if (!player) return;
    player.setEnableBlur(config.enableBlurDepth);
    player.setEnableSpring(config.enableSpring);
    player.setEnableScale(config.enableScale);
  }, [config.enableBlurDepth, config.enableSpring, config.enableScale, isFluid]);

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

  useEffect(() => {
    const songKey = playback?.songKey || '';
    const songOffset = songKey ? config.songOffsetsMs[songKey] || 0 : 0;
    const nextOffset = config.globalOffsetMs + songOffset;
    if (clockRef.current.offsetMs !== nextOffset) {
      clockRef.current.offsetMs = nextOffset;
      clockRef.current.pendingSeek = true;
    }
  }, [config.globalOffsetMs, config.songOffsetsMs, playback?.songKey]);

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
      disableAmllEmphasize(player);
      player.setLyricLines(amllLines, initialTime);
      clk.lastPushedMs = initialTime;
      clk.pendingSeek = false;
      if (clk.isPlaying) player.resume();
      else player.pause();
      player.update(0);

      const groups = (player as unknown as { currentLyricGroups?: InternalAmllGroup[] }).currentLyricGroups;
      if (groups && groups.length > 0) {
        for (let i = 0; i < groups.length; i++) {
          const grp = groups[i];
          if (!grp.element || !grp.element.isConnected) continue;
          driveLineWordsConcurrent(grp.mainLine, initialTime, grp.isActive, !!grp.mainLine?.lyricLine?.isDuet);
          if (grp.bgLine) {
            driveLineWordsConcurrent(grp.bgLine, initialTime, grp.isActive, true);
          }
        }
      }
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
              <div className="empty-song">未检测到 Apple Music 程序开启</div>
              <div className="empty-status">点击顶部歌曲信息栏即可一键启动 Apple Music，播放后将自动恢复歌词显示</div>
            </>
          )}
        </div>
      )}
    </div>
  );
};
