import React, { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { LayoutReason, LyricPlayer, type LyricLine } from '@applemusic-like-lyrics/core';
import '@applemusic-like-lyrics/core/style.css';
import {
  resolveEffectiveAlign,
  type AppConfig,
  type LyricDocumentDto,
  type PlaybackSnapshot,
} from '../types';
import { SmoothLyricsView } from './SmoothLyricsView';

function measureVisualTextLeft(el: HTMLElement): number {
  try {
    if (el.childNodes.length > 0 && (el.textContent || '').trim().length > 0) {
      const range = document.createRange();
      range.selectNodeContents(el);
      const rect = range.getBoundingClientRect();
      if (rect.width > 0) return rect.left;
    }
  } catch {
    // Fallback to element box
  }
  return el.getBoundingClientRect().left;
}

interface LyricsStageProps {
  config: AppConfig;
  playback: PlaybackSnapshot | null;
  lyrics: LyricDocumentDto | null;
  revealCounter?: number;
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
 * Guarantees every syllable renders as a single flat DOM layer with zero ghosting or scale glitches.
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
  const baseCtor = lineCtor
    ? (Object.getPrototypeOf(lineCtor) as { shouldEmphasize?: () => boolean } | null)
    : null;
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
 * Cancels & strips ALL AMLL built-in word Web Animations (both `emphasize` and `float`)
 * so AMLL's default -0.10em float never stacks on top of our restrained micro-lift transform.
 */
function purgeAmllWordAnimations(w: InternalAmllWord, el: HTMLElement): void {
  if (w.elementAnimations && w.elementAnimations.length > 0) {
    for (let j = w.elementAnimations.length - 1; j >= 0; j--) {
      const anim = w.elementAnimations[j];
      if (anim) {
        try {
          anim.cancel();
        } catch {
          // Ignore
        }
      }
      w.elementAnimations.splice(j, 1);
    }
  }

  if (typeof el.getAnimations === 'function') {
    const activeAnims = el.getAnimations({ subtree: true });
    for (let j = 0; j < activeAnims.length; j++) {
      try {
        activeAnims[j].cancel();
      } catch {
        // Ignore
      }
    }
  }

  if (w.shouldEmphasize || el.classList.contains('FmKaba_emphasize')) {
    w.shouldEmphasize = false;
    el.classList.remove('FmKaba_emphasize');
    if (w.subElements && w.subElements.length > 0) {
      el.textContent = w.word.trim();
      w.subElements = [];
    }
  }
}

function clearWordSweepStyles(el: HTMLElement): void {
  el.style.maskImage = 'none';
  el.style.webkitMaskImage = 'none';
  el.style.maskPosition = '';
  el.style.webkitMaskPosition = '';
  el.style.maskSize = '';
  el.style.webkitMaskSize = '';
  el.style.backgroundImage = '';
  el.style.backgroundOrigin = '';
  el.style.backgroundClip = '';
  el.style.webkitBackgroundClip = '';
  el.style.webkitTextFillColor = '';
  el.style.color = '';
  el.style.opacity = '';
  el.style.transform = '';
  el.style.textShadow = '';
}

interface LineDriveResult {
  isSinging: boolean;
  isOwnWindow: boolean;
  isBgVisibleWindow: boolean;
  firstStart: number;
  lastEnd: number;
}

/**
 * v1.4 Apple Music Native Dual-Vocal Physics & Syllable Gradient Sweep Driver (Section 2.3.1, Fig 12):
 *   1. Strict single-layer DOM rendering (zero stacked-text ghosting, ZERO text-shadow on transparent-fill spans).
 *   2. Strict 3-state timestamp gating for BOTH main and x-bg words (x-bg NEVER inherits parent white):
 *        - currentTime < word.begin : locked unsung grey-white (progress = 0)
 *        - word.begin <= t <= end   : 24% wide soft-edge gradient sweep (20%-26% spec), safe against end <= begin
 *        - currentTime > word.end   : locked sung pure white (progress = 1)
 *   3. Subtle singing-word micro-lift (`translateY(0 -> -2px)`) & sustained long-note breathing (`duration > 600ms`).
 *   4. Subtle outer-container zero-offset `filter: drop-shadow(0 0 6px rgba(255,255,255,0..0.18))` faded smoothly
 *      by progress (never applied as text-shadow on background-clip: text spans).
 */
function driveLineWordsSweep(
  lineEl: InternalAmllLineEl | undefined,
  currentMs: number,
  groupIsActive: boolean,
  isBgLine: boolean,
  parentMainActive: boolean,
  isHighRefresh: boolean
): LineDriveResult {
  if (!lineEl || !lineEl.element || !lineEl.element.isConnected) {
    return {
      isSinging: false,
      isOwnWindow: false,
      isBgVisibleWindow: false,
      firstStart: Infinity,
      lastEnd: -Infinity,
    };
  }
  const words = lineEl.splittedWords;
  const hasSplittedWords = Boolean(words && words.length > 0);

  let firstStart = Infinity;
  let lastEnd = -Infinity;
  if (hasSplittedWords) {
    for (let i = 0; i < words.length; i++) {
      if (words[i].startTime < firstStart) firstStart = words[i].startTime;
      if (words[i].endTime > lastEnd) lastEnd = words[i].endTime;
    }
  } else if (lineEl.lyricLine) {
    const ls = lineEl.lyricLine.startTime;
    const le = lineEl.lyricLine.endTime;
    if (Number.isFinite(ls)) {
      firstStart = ls;
      lastEnd = Number.isFinite(le) && le > ls ? le : ls + 4000;
    }
  }

  if (!Number.isFinite(firstStart) || !Number.isFinite(lastEnd)) {
    return {
      isSinging: false,
      isOwnWindow: false,
      isBgVisibleWindow: false,
      firstStart: Infinity,
      lastEnd: -Infinity,
    };
  }

  const isOwnWindow = currentMs >= firstStart - 60 && currentMs <= lastEnd + 280;
  // Background sub-lyrics stay visible for the ENTIRE duration their parent main line is active
  // (unsung grey before bg start, sweeping while singing, staying lit after bg ends until main line moves on!)
  const isBgVisibleWindow = isBgLine && (parentMainActive || groupIsActive || isOwnWindow);
  const isSinging = isBgLine ? isBgVisibleWindow : groupIsActive || isOwnWindow;

  lineEl.element.classList.toggle('v12-line-singing', isOwnWindow);
  lineEl.element.classList.toggle('v14-line-active', isSinging);

  // Sync parent .FmKaba_bgWrapper visibility strictly with parent main line lifecycle
  if (isBgLine) {
    const bgWrapper = lineEl.element.closest('.FmKaba_bgWrapper') as HTMLElement | null;
    if (bgWrapper) {
      bgWrapper.classList.toggle('v14-bg-visible', isBgVisibleWindow);
    }
  }

  // Non-dynamic (line-by-line) mode: AMLL sets plain textContent on children[0] with splittedWords = [].
  // Drive crisp white active highlight, subtle glow halo, and clean inactive dimming directly!
  if (!hasSplittedWords) {
    const mainTextEl = lineEl.element.children[0] as HTMLElement | undefined;
    const litAlpha = isBgLine ? 0.86 : 0.98;
    const inactiveAlpha = isBgLine ? 0.37 : 0.52;
    const targetGlow = isSinging ? (isBgLine ? '0.10' : '0.14') : '0';
    if (lineEl.element.dataset.v14LineGlow !== targetGlow) {
      lineEl.element.dataset.v14LineGlow = targetGlow;
      lineEl.element.style.setProperty('--v14-glow-alpha', targetGlow);
    }
    if (mainTextEl) {
      const stateKey = isSinging ? `nd-on:${litAlpha}` : `nd-off:${inactiveAlpha}`;
      if (mainTextEl.dataset.v14NdState !== stateKey) {
        mainTextEl.dataset.v14NdState = stateKey;
        mainTextEl.style.opacity = '1';
        mainTextEl.style.color = isSinging
          ? `rgba(255, 255, 255, ${litAlpha})`
          : `rgba(255, 255, 255, ${inactiveAlpha})`;
      }
    }
    return { isSinging, isOwnWindow, isBgVisibleWindow, firstStart, lastEnd };
  }

  if (!isSinging) {
    const wasDriven = lineEl.element.dataset.v14Driven === '1';
    const needsClean =
      lineEl.element.dataset.v14Init !== '1' ||
      wasDriven ||
      words[0].mainElement?.style.maskImage !== 'none';
    if (needsClean) {
      lineEl.element.dataset.v14Init = '1';
      lineEl.element.dataset.v14Driven = '0';
      lineEl.element.style.setProperty('--v14-glow-alpha', '0');
      for (let i = 0; i < words.length; i++) {
        const el = words[i].mainElement;
        if (!el) continue;
        purgeAmllWordAnimations(words[i], el);
        if (el.dataset.v14State !== 'idle' || el.style.maskImage !== 'none') {
          el.dataset.v14State = 'idle';
          el.dataset.v14Sweep = '';
          el.dataset.v14Motion = '';
          clearWordSweepStyles(el);
        }
      }
    }
    return { isSinging: false, isOwnWindow: false, isBgVisibleWindow, firstStart, lastEnd };
  }

  lineEl.element.dataset.v14Init = '1';
  lineEl.element.dataset.v14Driven = '1';

  // v1.4 Section 2.3.1 contrast palette (Main: 0.98 / 0.42, x-bg: 0.86 / 0.37)
  const litAlpha = isBgLine ? 0.86 : 0.98;
  const dimAlpha = isBgLine ? 0.37 : 0.42;

  // v1.4 24% soft-edge feather band (spec: 20%-26%, half = 12%) mapped from -12% to 112%
  const halfFeather = 12;

  let maxLineProgress = 0;
  let longNoteBreathBoost = 0;

  for (let i = 0; i < words.length; i++) {
    const w = words[i];
    const el = w.mainElement;
    if (!el) continue;
    purgeAmllWordAnimations(w, el);

    // Strict 3-state timestamp gating (prevents NaN when end <= begin and prevents x-bg pre-white)
    const rawDur = w.endTime - w.startTime;
    const safeDur = Math.max(1, rawDur);
    let p = 0;
    if (currentMs < w.startTime) {
      p = 0;
    } else if (currentMs > w.endTime) {
      p = 1;
    } else {
      p = Math.max(0, Math.min(1, (currentMs - w.startTime) / safeDur));
    }

    if (p > maxLineProgress) maxLineProgress = p;

    if (p <= 0) {
      if (el.dataset.v14State !== 'unsung' || el.style.maskImage !== 'none') {
        el.dataset.v14State = 'unsung';
        el.dataset.v14Sweep = '';
        el.style.maskImage = 'none';
        el.style.webkitMaskImage = 'none';
        el.style.backgroundImage = 'none';
        el.style.backgroundOrigin = '';
        el.style.backgroundClip = '';
        el.style.webkitBackgroundClip = '';
        el.style.webkitTextFillColor = '';
        el.style.textShadow = 'none';
        el.style.opacity = '1';
        el.style.color = `rgba(255, 255, 255, ${dimAlpha})`;
      }
      if (el.dataset.v14Motion !== '') {
        el.dataset.v14Motion = '';
        el.style.transform = '';
      }
    } else if (p >= 1) {
      if (el.dataset.v14State !== 'done' || el.style.maskImage !== 'none') {
        el.dataset.v14State = 'done';
        el.dataset.v14Sweep = '';
        el.style.maskImage = 'none';
        el.style.webkitMaskImage = 'none';
        el.style.backgroundImage = 'none';
        el.style.backgroundOrigin = '';
        el.style.backgroundClip = '';
        el.style.webkitBackgroundClip = '';
        el.style.webkitTextFillColor = '';
        el.style.textShadow = 'none';
        el.style.opacity = '1';
        el.style.color = `rgba(255, 255, 255, ${litAlpha})`;
      }
      if (el.dataset.v14Motion !== '') {
        el.dataset.v14Motion = '';
        el.style.transform = '';
      }
    } else {
      // Single-layer 24% wide soft-edge gradient sweep (ZERO text-shadow on transparent-fill span!)
      // 120Hz mode uses finer 0.25% sweep quantization & 0.02px lift steps; 60Hz uses 0.5% / 0.05px
      const center = -halfFeather + p * (100 + halfFeather * 2);
      const sweepPrecision = isHighRefresh ? 4 : 2;
      const qCenter = Math.round(center * sweepPrecision) / sweepPrecision;
      const sweepKey = `${qCenter}:${litAlpha}:${dimAlpha}`;

      if (el.dataset.v14State !== 'sweeping' || el.dataset.v14Sweep !== sweepKey || el.style.maskImage !== 'none') {
        const s1 = (qCenter - halfFeather).toFixed(2);
        const s2 = (qCenter + halfFeather).toFixed(2);
        el.dataset.v14State = 'sweeping';
        el.dataset.v14Sweep = sweepKey;
        el.style.maskImage = 'none';
        el.style.webkitMaskImage = 'none';
        el.style.textShadow = 'none';
        el.style.opacity = '1';
        el.style.color = 'transparent';
        el.style.backgroundImage =
          `linear-gradient(90deg, rgba(255, 255, 255, ${litAlpha}) ${s1}%, rgba(255, 255, 255, ${dimAlpha}) ${s2}%)`;
        el.style.backgroundOrigin = 'content-box';
        el.style.backgroundClip = 'text';
        el.style.webkitBackgroundClip = 'text';
        el.style.webkitTextFillColor = 'transparent';
      }

      // Ultra-subtle restrained micro-lift (max -1.0px, long note -1.15px + 1.2% gentle breath;
      // AMLL's built-in -0.10em float animation is fully canceled above so words never bounce high!)
      const wave = Math.sin(p * Math.PI);
      const isLongNote = rawDur > 600;
      const liftY = (isLongNote ? -1.15 : -1.0) * wave;
      const breathScale = isLongNote ? 1 + 0.012 * wave : 1;
      if (isLongNote && wave > longNoteBreathBoost) {
        longNoteBreathBoost = wave * 0.035;
      }

      const liftPrecision = isHighRefresh ? 50 : 20;
      const qLift = Math.round(liftY * liftPrecision) / liftPrecision;
      const qScale = Math.round(breathScale * 1000) / 1000;
      const motionKey = `${qLift}:${qScale}`;
      if (el.dataset.v14Motion !== motionKey) {
        el.dataset.v14Motion = motionKey;
        el.style.transform =
          qScale !== 1
            ? `translate3d(0, ${qLift.toFixed(2)}px, 0) scale(${qScale.toFixed(3)})`
            : `translate3d(0, ${qLift.toFixed(2)}px, 0)`;
      }
    }
  }

  // Outer-container lightweight zero-offset white drop-shadow halo (max 0.18 per spec, fades smoothly with progress)
  const baseGlow = isOwnWindow && maxLineProgress > 0
    ? Math.min(0.18, (isBgLine ? 0.11 : 0.15) * Math.min(1, maxLineProgress * 1.4) + longNoteBreathBoost)
    : 0;
  const qGlow = (Math.round(baseGlow * 50) / 50).toFixed(2);
  if (lineEl.element.dataset.v14LineGlow !== qGlow) {
    lineEl.element.dataset.v14LineGlow = qGlow;
    lineEl.element.style.setProperty('--v14-glow-alpha', qGlow);
  }

  return { isSinging: true, isOwnWindow, isBgVisibleWindow, firstStart, lastEnd };
}

/**
 * v1.5 Depth-of-Field Blur Driver (Section 2.3.1, Fig 12 & Requirement #4):
 *   - All concurrently active main + x-bg groups stay at `blur(0px)` & `opacity: 1` (razor sharp).
 *   - Requirement #4: NEVER blur the whole screen during intro, inter-line gap, or cold start!
 *     When no exact singing window is active:
 *       * Intro (before first line): anchor clear focus (`blur(0px)`, `opacity: 1`) on line 0 (unsung grey).
 *       * Gap between lines: anchor clear focus on upcoming line (if within 1500ms) or just-sung `lastStartedIdx`.
 *   - Inactive lines receive stepped Gaussian blur by line distance from the focused/active group range:
 *       ±1 line : blur(1.9px), opacity 0.80
 *       ±2 lines: blur(3.6px), opacity 0.62
 *       ±3+     : blur(4.7px), opacity 0.46
 */
function applyDepthOfField(
  groups: InternalAmllGroup[],
  groupActiveFlags: boolean[],
  lastStartedIdx: number,
  nextUpcomingIdx: number,
  nextUpcomingGapMs: number,
  enableBlurDepth: boolean
): void {
  let minActive = Infinity;
  let maxActive = -1;
  for (let i = 0; i < groupActiveFlags.length; i++) {
    if (groupActiveFlags[i]) {
      if (i < minActive) minActive = i;
      if (i > maxActive) maxActive = i;
    }
  }

  // Requirement #4: guarantee a clear focal line during intro / interlude / cold start (NEVER all-blurred!)
  let focalOverrideIdx = -1;
  if (maxActive < 0 && groups.length > 0) {
    if (lastStartedIdx < 0) {
      focalOverrideIdx = 0; // Intro: clearly anchor on line 1 (index 0)
    } else if (nextUpcomingIdx >= 0 && nextUpcomingGapMs >= 0 && nextUpcomingGapMs <= 1500) {
      focalOverrideIdx = nextUpcomingIdx;
    } else {
      focalOverrideIdx = lastStartedIdx;
    }
    minActive = focalOverrideIdx;
    maxActive = focalOverrideIdx;
  }

  for (let i = 0; i < groups.length; i++) {
    const grp = groups[i];
    if (!grp.element || !grp.element.isConnected) continue;

    const isClearFocus = groupActiveFlags[i] || i === focalOverrideIdx;
    let dist = 0;
    if (!isClearFocus) {
      if (i < minActive) dist = minActive - i;
      else if (i > maxActive) dist = i - maxActive;
    }

    let blurPx = 0;
    let opacityVal = 1;
    if (!isClearFocus) {
      if (dist === 1) {
        blurPx = enableBlurDepth ? 1.9 : 0;
        opacityVal = 0.80;
      } else if (dist === 2) {
        blurPx = enableBlurDepth ? 3.6 : 0;
        opacityVal = 0.62;
      } else {
        blurPx = enableBlurDepth ? 4.7 : 0;
        opacityVal = 0.46;
      }
    }

    const dofKey = `${blurPx}:${opacityVal}:${isClearFocus ? 1 : 0}`;
    if (grp.element.dataset.v14Dof !== dofKey) {
      grp.element.dataset.v14Dof = dofKey;
      grp.element.classList.toggle('v14-group-active', isClearFocus);
      grp.element.style.setProperty('--v14-dof-blur', `${blurPx}px`);
      grp.element.style.setProperty('--v14-dof-opacity', String(opacityVal));
    }
  }
}

export const LyricsStage: React.FC<LyricsStageProps> = ({
  config,
  playback,
  lyrics,
  revealCounter = 0,
}) => {
  const isFluid = config.animationMode !== 'smooth';
  const targetEffectiveAlign = resolveEffectiveAlign(config);
  const targetAlignMode: 'auto' | 'fixed' =
    config.textAlign === 'auto' || config.textAlign === 'mirror' ? 'auto' : 'fixed';

  // v1.6.1 (Req #4 & #6): Synchronized 540ms FLIP horizontal slide animation whenever
  // left/right dock switches or alignment/mirror flips (zero abrupt teleportation!)
  const stageRef = useRef<HTMLDivElement | null>(null);
  const [appliedAlign, setAppliedAlign] = useState<{
    effectiveAlign: 'left' | 'center' | 'right';
    alignMode: 'auto' | 'fixed';
  }>({ effectiveAlign: targetEffectiveAlign, alignMode: targetAlignMode });
  const pendingFlipRef = useRef<Map<HTMLElement, number> | null>(null);

  useLayoutEffect(() => {
    if (
      appliedAlign.effectiveAlign === targetEffectiveAlign &&
      appliedAlign.alignMode === targetAlignMode
    ) {
      return;
    }
    const stageEl = stageRef.current;
    if (stageEl) {
      const vp = stageEl.getBoundingClientRect();
      const targets = stageEl.querySelectorAll<HTMLElement>(
        '.FmKaba_lyricMainLine, [data-amll-role="translation"], [data-amll-role="romanization"], .smooth-original, .smooth-romaji, .smooth-trans'
      );
      const before = new Map<HTMLElement, number>();
      targets.forEach((el) => {
        const r = el.getBoundingClientRect();
        if (r.height > 0 && r.bottom >= vp.top - 120 && r.top <= vp.bottom + 120) {
          before.set(el, measureVisualTextLeft(el));
        }
      });
      pendingFlipRef.current = before;
    }
    setAppliedAlign({ effectiveAlign: targetEffectiveAlign, alignMode: targetAlignMode });
  }, [targetEffectiveAlign, targetAlignMode, appliedAlign.effectiveAlign, appliedAlign.alignMode]);

  useLayoutEffect(() => {
    const before = pendingFlipRef.current;
    if (!before || before.size === 0) return;
    pendingFlipRef.current = null;

    before.forEach((prevLeft, el) => {
      if (!el.isConnected) return;
      const nextLeft = measureVisualTextLeft(el);
      const dx = prevLeft - nextLeft;
      if (Number.isFinite(dx) && Math.abs(dx) >= 2 && Math.abs(dx) < 1600) {
        try {
          el.animate(
            [
              { transform: `translate3d(${dx.toFixed(1)}px, 0, 0)` },
              { transform: 'translate3d(0, 0, 0)' },
            ],
            {
              duration: 540,
              easing: 'cubic-bezier(0.16, 1, 0.3, 1)',
            }
          );
        } catch {
          // Ignore environments without Web Animations API
        }
      }
    });
  }, [appliedAlign.effectiveAlign, appliedAlign.alignMode]);

  const effectiveAlign = appliedAlign.effectiveAlign;
  const alignMode = appliedAlign.alignMode;
  const containerRef = useRef<HTMLDivElement | null>(null);
  const playerRef = useRef<LyricPlayer | null>(null);
  const enableBlurRef = useRef<boolean>(config.enableBlurDepth);
  enableBlurRef.current = config.enableBlurDepth;
  const frameRateModeRef = useRef<60 | 120>(config.frameRateMode === 120 ? 120 : 60);
  frameRateModeRef.current = config.frameRateMode === 120 ? 120 : 60;

  const [isBrowsing, setIsBrowsing] = useState(false);
  const browseTimerRef = useRef<number | null>(null);

  const triggerBrowseClarity = useCallback(() => {
    setIsBrowsing(true);
    if (browseTimerRef.current !== null) window.clearTimeout(browseTimerRef.current);
    browseTimerRef.current = window.setTimeout(() => {
      setIsBrowsing(false);
      browseTimerRef.current = null;
    }, 2200);
  }, []);

  useEffect(() => {
    return () => {
      if (browseTimerRef.current !== null) window.clearTimeout(browseTimerRef.current);
    };
  }, []);

  // 60fps local continuous high-precision clock (v1.4 Section 2.3.1):
  // Advances monotonically via performance.now() delta; smoothly catches up ONLY when drift > 120ms;
  // freezes immediately on pause.
  const clockRef = useRef({
    songKey: '',
    isPlaying: false,
    displayPosMs: 0,
    targetP0Ms: 0,
    targetAnchorPerfMs: 0,
    durationMs: 0,
    offsetMs: 0,
    lastPushedMs: -1,
    pendingSeek: false,
  });

  const driveAllGroups = useCallback((player: LyricPlayer, currentMs: number) => {
    const groups = (player as unknown as { currentLyricGroups?: InternalAmllGroup[] }).currentLyricGroups;
    if (!groups || groups.length === 0) return;

    const groupActiveFlags = new Array<boolean>(groups.length);
    let lastStartedIdx = -1;
    let nextUpcomingIdx = -1;
    let nextUpcomingGapMs = Infinity;

    const isHighRefresh = frameRateModeRef.current === 120;
    for (let i = 0; i < groups.length; i++) {
      const grp = groups[i];
      const fallbackStart = grp.mainLine?.lyricLine?.startTime;
      const fallbackEnd = grp.mainLine?.lyricLine?.endTime;

      if (!grp.element || !grp.element.isConnected) {
        const offScreenActive =
          grp.isActive ||
          (Number.isFinite(fallbackStart) &&
            Number.isFinite(fallbackEnd) &&
            currentMs >= (fallbackStart as number) - 60 &&
            currentMs <= (fallbackEnd as number) + 280);
        groupActiveFlags[i] = offScreenActive;
        if (Number.isFinite(fallbackStart)) {
          if ((fallbackStart as number) <= currentMs) {
            lastStartedIdx = i;
          } else if (nextUpcomingIdx < 0) {
            nextUpcomingIdx = i;
            nextUpcomingGapMs = (fallbackStart as number) - currentMs;
          }
        }
        continue;
      }

      const mainRes = driveLineWordsSweep(grp.mainLine, currentMs, grp.isActive, false, false, isHighRefresh);
      const parentMainActive = mainRes.isSinging || mainRes.isOwnWindow;
      const bgRes = grp.bgLine
        ? driveLineWordsSweep(grp.bgLine, currentMs, grp.isActive, true, parentMainActive, isHighRefresh)
        : {
            isSinging: false,
            isOwnWindow: false,
            isBgVisibleWindow: false,
            firstStart: Infinity,
            lastEnd: -Infinity,
          };

      const groupSinging =
        mainRes.isSinging || bgRes.isSinging || mainRes.isOwnWindow || bgRes.isOwnWindow;
      groupActiveFlags[i] = groupSinging;

      const resolvedStart = Number.isFinite(mainRes.firstStart)
        ? mainRes.firstStart
        : Number.isFinite(fallbackStart)
          ? (fallbackStart as number)
          : Infinity;

      if (resolvedStart <= currentMs) {
        lastStartedIdx = i;
      } else if (nextUpcomingIdx < 0 && Number.isFinite(resolvedStart)) {
        nextUpcomingIdx = i;
        nextUpcomingGapMs = resolvedStart - currentMs;
      }
    }

    applyDepthOfField(
      groups,
      groupActiveFlags,
      lastStartedIdx,
      nextUpcomingIdx,
      nextUpcomingGapMs,
      enableBlurRef.current
    );
  }, []);

  useEffect(() => {
    if (!isFluid) return;
    const host = containerRef.current;
    if (!host) return;

    const player = new LyricPlayer();
    (player as unknown as { supportMaskImage: boolean }).supportMaskImage = false;
    if (
      typeof (player as unknown as { setLyricProcessConfig?: (cfg: Record<string, boolean>) => void })
        .setLyricProcessConfig === 'function'
    ) {
      (player as unknown as { setLyricProcessConfig: (cfg: Record<string, boolean>) => void }).setLyricProcessConfig({
        cleanUnintentionalOverlaps: false,
      });
    }
    player.setWordFadeWidth(0.45);
    // v1.4 Strict 50% vertical centering (Section 2.3.1: never top-biased 0.30-0.38!)
    player.setAlignAnchor('center');
    player.setAlignPosition(0.5);
    // v1.4 Staggered spring physics tuning (stiffness 180-220, damping 24-28)
    player.setLinePosYSpringParams({ mass: 1, stiffness: 195, damping: 26, soft: false });
    player.setLineScaleSpringParams({ mass: 1, stiffness: 195, damping: 26, soft: false });
    player.setEnableAutoSeekDetection(false);
    // Depth-of-field blur is driven deterministically by v1.4 applyDepthOfField
    player.setEnableBlur(false);
    player.setEnableSpring(config.enableSpring);
    player.setEnableScale(config.enableScale);

    const el = player.getElement();
    el.style.width = '100%';
    el.style.height = '100%';
    host.appendChild(el);
    disableAmllEmphasize(player);
    playerRef.current = player;

    // ResizeObserver: immediately re-center active line at 50% on dock switch, taskbar change or free resize
    const ro = new ResizeObserver(() => {
      try {
        player.calcLayout(LayoutReason.Resize);
        player.update(0);
        const clk = clockRef.current;
        driveAllGroups(player, Math.max(0, clk.displayPosMs + clk.offsetMs));
      } catch {
        // Ignore transient resize errors
      }
    });
    ro.observe(host);

    let rafId = 0;
    let lastFrameTime = performance.now();

    const tick = (nowPerf: number) => {
      const elapsedSinceRender = Math.max(0, nowPerf - lastFrameTime);
      const clk = clockRef.current;

      // v1.6.1 (Fix #8): 120Hz runs at pure native rAF (minIntervalMs = 0) with zero software frame drops;
      // 60Hz caps cadence cleanly at 15.8ms for power savings.
      const targetFps = frameRateModeRef.current === 120 ? 120 : 60;
      const minIntervalMs = targetFps === 120 ? 0 : 15.8;
      if (!clk.pendingSeek && minIntervalMs > 0 && elapsedSinceRender < minIntervalMs) {
        rafId = requestAnimationFrame(tick);
        return;
      }

      const delta = Math.min(64, elapsedSinceRender);
      lastFrameTime = nowPerf;

      if (clk.isPlaying && clk.targetAnchorPerfMs > 0) {
        const targetNow = clk.targetP0Ms + Math.max(0, nowPerf - clk.targetAnchorPerfMs);

        if (clk.pendingSeek) {
          clk.displayPosMs = targetNow;
        } else {
          const error = targetNow - clk.displayPosMs;
          let step = delta;
          // Smooth catch-up ONLY when drift exceeds 120ms threshold (eliminates low-freq SMTC jitter)
          if (Math.abs(error) > 120) {
            const rate = Math.max(0.88, Math.min(1.12, 1 + error / 1100));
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
      driveAllGroups(player, effectiveMs);

      rafId = requestAnimationFrame(tick);
    };

    rafId = requestAnimationFrame(tick);

    return () => {
      cancelAnimationFrame(rafId);
      ro.disconnect();
      try {
        player.dispose();
      } catch {
        // Ignore cleanup errors
      }
      playerRef.current = null;
      host.innerHTML = '';
    };
  }, [isFluid, driveAllGroups]);

  useEffect(() => {
    const player = playerRef.current;
    if (!player) return;
    player.setEnableBlur(false);
    player.setEnableSpring(config.enableSpring);
    player.setEnableScale(config.enableScale);
    const clk = clockRef.current;
    driveAllGroups(player, Math.max(0, clk.displayPosMs + clk.offsetMs));
  }, [config.enableBlurDepth, config.enableSpring, config.enableScale, isFluid, driveAllGroups]);

  useEffect(() => {
    const player = playerRef.current;
    const clk = clockRef.current;
    const nowPerf = performance.now();

    if (!playback || !playback.hasSession) {
      clk.isPlaying = false;
      clk.displayPosMs = 0;
      clk.targetP0Ms = 0;
      clk.targetAnchorPerfMs = nowPerf;
      clk.songKey = '';
      player?.pause();
      return;
    }

    const nowEpoch = Date.now();
    const liveIncoming = playback.isPlaying
      ? Math.max(0, playback.positionMs + Math.max(0, nowEpoch - playback.anchorUnixMs))
      : Math.max(0, playback.positionMs);

    const isTrackSwitch = playback.songKey !== clk.songKey;
    const isBackwardReplay =
      !isTrackSwitch &&
      (liveIncoming + 1400 < clk.displayPosMs || (clk.displayPosMs > 3000 && liveIncoming <= 1500));
    const jumpMs = Math.abs(liveIncoming - clk.displayPosMs);
    const isGenuineSeek =
      isTrackSwitch || isBackwardReplay || !!playback.isSeek || jumpMs > 1400 || clk.lastPushedMs < 0;

    clk.songKey = playback.songKey;
    clk.targetP0Ms = liveIncoming;
    clk.targetAnchorPerfMs = nowPerf;
    clk.durationMs = playback.durationMs || 0;
    clk.isPlaying = playback.isPlaying;

    if (isGenuineSeek) {
      clk.displayPosMs = liveIncoming;
      clk.lastPushedMs = -1;
      clk.pendingSeek = true;
    } else if (!playback.isPlaying) {
      clk.displayPosMs = liveIncoming;
    }

    if (player) {
      if (isGenuineSeek) {
        const immediateMs = Math.max(0, Math.round(liveIncoming + clk.offsetMs));
        try {
          player.setCurrentTime(immediateMs, true);
          clk.lastPushedMs = immediateMs;
          clk.pendingSeek = false;
          player.update(0);
          driveAllGroups(player, immediateMs);
        } catch {
          // Ignore transient seek update failure
        }
      }
      if (playback.isPlaying) player.resume();
      else player.pause();
    }
  }, [playback, isFluid, driveAllGroups]);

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
          // Tier 2 (immediately below original): official transliteration / phonetic / romaji
          translatedLyric: config.showRomaji && l.romanLyric ? l.romanLyric : '',
          // Tier 3 (optional below transliteration): Chinese translation
          romanLyric: config.showTranslation && l.translatedLyric ? l.translatedLyric : '',
          isBG: !!l.isBG,
          isDuet: !!l.isDuet,
        };
      });
  }, [lyrics, config.showRomaji, config.showTranslation]);

  const amllLinesRef = useRef<LyricLine[]>([]);
  amllLinesRef.current = amllLines;

  const getLiveEffectiveMs = useCallback((): number => {
    const clk = clockRef.current;
    let baseMs = clk.displayPosMs;
    if (clk.isPlaying && clk.targetAnchorPerfMs > 0) {
      const liveNow = clk.targetP0Ms + Math.max(0, performance.now() - clk.targetAnchorPerfMs);
      baseMs = clk.durationMs > 0 ? Math.min(clk.durationMs, liveNow) : liveNow;
      clk.displayPosMs = baseMs;
    }
    return Math.max(0, Math.round(baseMs + clk.offsetMs));
  }, []);

  useEffect(() => {
    if (!isFluid) return;
    const player = playerRef.current;
    if (!player) return;

    const clk = clockRef.current;
    const initialTime = getLiveEffectiveMs();

    try {
      disableAmllEmphasize(player);
      player.setLyricLines(amllLines, initialTime);
      player.calcLayout(LayoutReason.Resize);
      player.setCurrentTime(initialTime, true);
      clk.lastPushedMs = initialTime;
      clk.pendingSeek = false;
      if (clk.isPlaying) player.resume();
      else player.pause();
      player.update(0);
      driveAllGroups(player, initialTime);
    } catch (err) {
      console.error('[LyricsStage] setLyricLines failed:', err);
    }

    // Follow up on next animation frame after ResizeObserver & DOM virtualization settle
    // so both cold-start and mid-session track switches immediately land on a sharp centered focal line.
    let rafId = requestAnimationFrame(() => {
      const p = playerRef.current;
      if (!p) return;
      try {
        const ms = getLiveEffectiveMs();
        p.calcLayout(LayoutReason.Resize);
        p.setCurrentTime(ms, true);
        clockRef.current.lastPushedMs = ms;
        clockRef.current.pendingSeek = false;
        p.update(0);
        driveAllGroups(p, ms);
      } catch {
        // Ignore transient follow-up error
      }
    });

    return () => {
      cancelAnimationFrame(rafId);
    };
  }, [amllLines, isFluid, driveAllGroups, getLiveEffectiveMs]);

  // v1.5 Requirement #4: Re-measure real non-zero clientHeight & rebuild lyric metrics cleanly
  // after main window reveals from Splash Screen (equivalent to a clean fresh render on first frame!).
  useEffect(() => {
    if (!isFluid || revealCounter <= 0) return;
    let cancelled = false;
    let raf1 = 0;
    let raf2 = 0;

    const snap = (rebuildLines: boolean) => {
      if (cancelled) return;
      const player = playerRef.current;
      if (!player) return;
      try {
        const clk = clockRef.current;
        const ms = getLiveEffectiveMs();
        const currentLines = amllLinesRef.current;
        if (rebuildLines && currentLines.length > 0) {
          disableAmllEmphasize(player);
          player.setLyricLines(currentLines, ms);
        }
        player.calcLayout(LayoutReason.Resize);
        player.setCurrentTime(ms, true);
        clk.lastPushedMs = ms;
        clk.pendingSeek = false;
        if (clk.isPlaying) player.resume();
        else player.pause();
        player.update(0);
        driveAllGroups(player, ms);
      } catch {
        // Ignore transient snap failure
      }
    };

    const fontsReady = document.fonts ? document.fonts.ready : Promise.resolve();
    fontsReady.then(() => {
      if (cancelled) return;
      raf1 = requestAnimationFrame(() => {
        snap(true);
        raf2 = requestAnimationFrame(() => snap(false));
      });
    });

    return () => {
      cancelled = true;
      cancelAnimationFrame(raf1);
      cancelAnimationFrame(raf2);
    };
  }, [revealCounter, isFluid, driveAllGroups, getLiveEffectiveMs]);

  const hasLyrics = amllLines.length > 0;

  return (
    <div
      ref={stageRef}
      className={`lyrics-stage align-${effectiveAlign} align-mode-${alignMode} backdrop-${config.backdropStyle} anim-${config.animationMode} ${
        config.enableBlurDepth ? 'dof-enabled' : 'dof-disabled'
      } ${isBrowsing ? 'is-browsing' : ''}`}
      onWheel={triggerBrowseClarity}
      style={
        {
          '--amll-lp-font-size': `${config.fontSize}px`,
          '--shadow-alpha': Math.min(1, config.textShadowIntensity * 0.72),
          '--shadow-blur': `${Math.round(config.textShadowIntensity * 10)}px`,
          '--shadow-spread': `${Math.round(config.textShadowIntensity * 3)}px`,
        } as React.CSSProperties
      }
    >
      {isFluid ? (
        <div ref={containerRef} className="amll-mount" style={{ opacity: hasLyrics ? 1 : 0 }} />
      ) : (
        <SmoothLyricsView
          config={config}
          effectiveAlign={effectiveAlign}
          alignMode={alignMode}
          playback={playback}
          lyrics={lyrics}
          revealCounter={revealCounter}
        />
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
