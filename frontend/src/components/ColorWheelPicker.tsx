import React, { useEffect, useRef, useState } from 'react';
import { Plus, Palette } from 'lucide-react';
import { applyBrightnessAndAlpha, argbHexToRgba, rgbaToArgbHex, type BackdropStyle } from '../types';
import { ToggleSwitch } from './ToggleSwitch';

interface ColorWheelPickerProps {
  backdropStyle: BackdropStyle;
  activeArgb: string;
  useSystemAccent: boolean;
  systemAccentHex: string;
  customColorSlots: string[];
  onChangeArgb: (nextArgb: string) => void;
  onPreviewArgb?: (nextArgb: string) => void;
  onCommitArgb?: () => void;
  onToggleSystemAccent: (enable: boolean) => void;
  onSaveColorSlot: (hexRgb: string) => void;
}

function rgbToHsv(r: number, g: number, b: number): { h: number; s: number; v: number } {
  const rn = r / 255;
  const gn = g / 255;
  const bn = b / 255;
  const max = Math.max(rn, gn, bn);
  const min = Math.min(rn, gn, bn);
  const d = max - min;
  let h = 0;
  if (d !== 0) {
    if (max === rn) h = ((gn - bn) / d) % 6;
    else if (max === gn) h = (bn - rn) / d + 2;
    else h = (rn - gn) / d + 4;
    h = Math.round(h * 60);
    if (h < 0) h += 360;
  }
  const s = max === 0 ? 0 : d / max;
  return { h, s, v: max };
}

function hsvToRgb(h: number, s: number, v: number): { r: number; g: number; b: number } {
  const c = v * s;
  const x = c * (1 - Math.abs(((h / 60) % 2) - 1));
  const m = v - c;
  let rp = 0, gp = 0, bp = 0;
  if (h < 60) [rp, gp, bp] = [c, x, 0];
  else if (h < 120) [rp, gp, bp] = [x, c, 0];
  else if (h < 180) [rp, gp, bp] = [0, c, x];
  else if (h < 240) [rp, gp, bp] = [0, x, c];
  else if (h < 300) [rp, gp, bp] = [x, 0, c];
  else [rp, gp, bp] = [c, 0, x];
  return {
    r: Math.round((rp + m) * 255),
    g: Math.round((gp + m) * 255),
    b: Math.round((bp + m) * 255),
  };
}

function rgbToHex(r: number, g: number, b: number): string {
  const h = (n: number) => Math.max(0, Math.min(255, Math.round(n))).toString(16).padStart(2, '0').toUpperCase();
  return `#${h(r)}${h(g)}${h(b)}`;
}

const WHEEL_SIZE = 122;

export const ColorWheelPicker: React.FC<ColorWheelPickerProps> = ({
  backdropStyle,
  activeArgb,
  useSystemAccent,
  systemAccentHex,
  customColorSlots,
  onChangeArgb,
  onPreviewArgb,
  onCommitArgb,
  onToggleSystemAccent,
  onSaveColorSlot,
}) => {
  const emitLiveArgb = (nextArgb: string) => {
    if (onPreviewArgb) onPreviewArgb(nextArgb);
    else onChangeArgb(nextArgb);
  };
  const { r, g, b, hexRgb, alpha255 } = argbHexToRgba(activeArgb);
  const hsv = rgbToHsv(r, g, b);

  const [hexInput, setHexInput] = useState(hexRgb);
  const [hexInvalid, setHexInvalid] = useState(false);
  const canvasRef = useRef<HTMLCanvasElement | null>(null);
  const draggingRef = useRef(false);

  useEffect(() => {
    setHexInput(hexRgb);
    setHexInvalid(false);
  }, [hexRgb]);

  // Render high-DPI HSV circular wheel whenever brightness (v) changes
  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas) return;
    const dpr = window.devicePixelRatio || 1;
    const pxSize = Math.round(WHEEL_SIZE * dpr);
    if (canvas.width !== pxSize || canvas.height !== pxSize) {
      canvas.width = pxSize;
      canvas.height = pxSize;
    }
    const ctx = canvas.getContext('2d');
    if (!ctx) return;

    const img = ctx.createImageData(pxSize, pxSize);
    const data = img.data;
    const cx = pxSize / 2;
    const cy = pxSize / 2;
    const radius = pxSize / 2 - 2 * dpr;
    const val = Math.max(0.18, hsv.v);

    for (let y = 0; y < pxSize; y++) {
      for (let x = 0; x < pxSize; x++) {
        const dx = x - cx;
        const dy = y - cy;
        const dist = Math.sqrt(dx * dx + dy * dy);
        const idx = (y * pxSize + x) * 4;
        if (dist <= radius + 1) {
          const sat = Math.min(1, dist / radius);
          let angle = (Math.atan2(dy, dx) * 180) / Math.PI;
          if (angle < 0) angle += 360;
          const rgb = hsvToRgb(angle, sat, val);
          const edgeAlpha = dist <= radius ? 255 : Math.max(0, Math.round((1 - (dist - radius)) * 255));
          data[idx] = rgb.r;
          data[idx + 1] = rgb.g;
          data[idx + 2] = rgb.b;
          data[idx + 3] = edgeAlpha;
        } else {
          data[idx + 3] = 0;
        }
      }
    }
    ctx.putImageData(img, 0, 0);
  }, [Math.round(hsv.v * 50)]);

  const pickFromClientPoint = (clientX: number, clientY: number) => {
    const canvas = canvasRef.current;
    if (!canvas) return;
    const rect = canvas.getBoundingClientRect();
    const cx = rect.left + rect.width / 2;
    const cy = rect.top + rect.height / 2;
    const radius = rect.width / 2 - 2;
    const dx = clientX - cx;
    const dy = clientY - cy;
    const dist = Math.min(radius, Math.sqrt(dx * dx + dy * dy));
    let angle = (Math.atan2(dy, dx) * 180) / Math.PI;
    if (angle < 0) angle += 360;
    const sat = Math.max(0, Math.min(1, dist / Math.max(1, radius)));
    const nextV = hsv.v < 0.12 ? 0.5 : hsv.v;
    const nextRgb = hsvToRgb(angle, sat, nextV);
    const nextHex = rgbToHex(nextRgb.r, nextRgb.g, nextRgb.b);
    if (useSystemAccent) onToggleSystemAccent(false);
    emitLiveArgb(rgbaToArgbHex(nextHex, backdropStyle === 'opaque' ? 255 : alpha255));
  };

  const handlePointerDown = (e: React.PointerEvent<HTMLCanvasElement>) => {
    draggingRef.current = true;
    e.currentTarget.setPointerCapture(e.pointerId);
    pickFromClientPoint(e.clientX, e.clientY);
  };

  const handlePointerMove = (e: React.PointerEvent<HTMLCanvasElement>) => {
    if (!draggingRef.current) return;
    pickFromClientPoint(e.clientX, e.clientY);
  };

  const handlePointerUp = (e: React.PointerEvent<HTMLCanvasElement>) => {
    draggingRef.current = false;
    try {
      e.currentTarget.releasePointerCapture(e.pointerId);
    } catch {
      // Ignore
    }
    onCommitArgb?.();
  };

  const handleHexChange = (raw: string) => {
    setHexInput(raw);
    const cleaned = raw.trim().replace(/^#/, '');
    if (/^[0-9a-fA-F]{6}$/.test(cleaned)) {
      setHexInvalid(false);
      if (useSystemAccent) onToggleSystemAccent(false);
      onChangeArgb(rgbaToArgbHex('#' + cleaned.toUpperCase(), backdropStyle === 'opaque' ? 255 : alpha255));
    } else {
      setHexInvalid(true);
    }
  };

  const handleBrightnessChange = (vPct: number) => {
    const nextRgb = hsvToRgb(hsv.h, hsv.s, Math.max(0, Math.min(1, vPct / 100)));
    const nextHex = rgbToHex(nextRgb.r, nextRgb.g, nextRgb.b);
    // Keep system accent enabled when user only adjusts brightness so folded accent responds live!
    emitLiveArgb(rgbaToArgbHex(nextHex, backdropStyle === 'opaque' ? 255 : alpha255));
  };

  const foldedAccentRgb = argbHexToRgba(
    applyBrightnessAndAlpha(systemAccentHex || '#0078D4', activeArgb, backdropStyle === 'opaque')
  ).hexRgb;

  // Compute thumb coordinates on wheel
  const rad = (hsv.h * Math.PI) / 180;
  const wheelR = WHEEL_SIZE / 2 - 4;
  const thumbX = WHEEL_SIZE / 2 + Math.cos(rad) * hsv.s * wheelR;
  const thumbY = WHEEL_SIZE / 2 + Math.sin(rad) * hsv.s * wheelR;

  const normalizedSlots = Array.from({ length: 5 }, (_, i) => customColorSlots[i] || '');

  return (
    <div className="argb-box">
      {/* System Accent Color Toggle */}
      <div className="toggle-row">
        <span className="sys-accent-label">
          <Palette size={13} />
          <span>跟随 Windows 系统主题色</span>
          <span
            className="sys-accent-dot"
            style={{ background: systemAccentHex || '#0078D4' }}
            title={`当前系统主题色 ${systemAccentHex}`}
          />
        </span>
        <ToggleSwitch
          checked={useSystemAccent}
          onChange={onToggleSystemAccent}
          ariaLabel="跟随 Windows 系统主题色"
        />
      </div>

      {/* Circular HSV Color Wheel + HEX Input + Brightness */}
      <div className={`wheel-panel ${useSystemAccent ? 'is-accent-follow' : ''}`}>
        <div className="wheel-wrap" style={{ width: WHEEL_SIZE, height: WHEEL_SIZE }}>
          <canvas
            ref={canvasRef}
            className="color-wheel-canvas"
            style={{ width: WHEEL_SIZE, height: WHEEL_SIZE }}
            onPointerDown={handlePointerDown}
            onPointerMove={handlePointerMove}
            onPointerUp={handlePointerUp}
          />
          <div
            className="wheel-thumb"
            style={{
              left: `${thumbX}px`,
              top: `${thumbY}px`,
              background: hexRgb,
            }}
          />
        </div>

        <div className="wheel-controls">
          <div className="hex-input-row">
            <span
              className="color-preview-chip"
              style={{ background: useSystemAccent ? foldedAccentRgb : hexRgb }}
              title={useSystemAccent ? `折算后实际底色 ${foldedAccentRgb}` : hexRgb}
            />
            <input
              type="text"
              className={`hex-input ${hexInvalid ? 'is-invalid' : ''}`}
              value={useSystemAccent ? foldedAccentRgb : hexInput}
              maxLength={7}
              placeholder="#RRGGBB"
              onChange={(e) => handleHexChange(e.target.value)}
              spellCheck={false}
            />
            <button
              type="button"
              className="mini-action primary"
              onClick={() => onSaveColorSlot(useSystemAccent ? foldedAccentRgb : hexRgb)}
              title="将当前颜色保存到 5 个自选色槽（满 5 个后自动覆盖最早一格）"
            >
              <Plus size={12} /> 存色
            </button>
          </div>

          {useSystemAccent && (
            <div className="accent-fold-hint">
              已按下方亮度（{Math.round(hsv.v * 100)}%）与透明度折算系统主题色，防止泛白刺眼
            </div>
          )}

          <div className="slider-row">
            <div className="slider-label">
              <span>亮度</span>
              <span>{Math.round(hsv.v * 100)}%</span>
            </div>
            <input
              type="range"
              min={0}
              max={100}
              style={{ ['--pct' as string]: `${Math.round(hsv.v * 100)}%` }}
              value={Math.round(hsv.v * 100)}
              onChange={(e) => handleBrightnessChange(Number(e.target.value))}
              onPointerUp={() => onCommitArgb?.()}
              onKeyUp={() => onCommitArgb?.()}
            />
          </div>

          {backdropStyle !== 'opaque' && (
            <div className="slider-row">
              <div className="slider-label">
                <span>透明度</span>
                <span>{Math.round((alpha255 / 255) * 100)}%</span>
              </div>
              <input
                type="range"
                min={6}
                max={240}
                style={{
                  ['--pct' as string]: `${Math.round(((Math.min(240, Math.max(6, alpha255)) - 6) / 234) * 100)}%`,
                }}
                value={alpha255}
                onChange={(e) => emitLiveArgb(rgbaToArgbHex(hexRgb, Number(e.target.value)))}
                onPointerUp={() => onCommitArgb?.()}
                onKeyUp={() => onCommitArgb?.()}
              />
            </div>
          )}
        </div>
      </div>

      {/* 5 Fixed Custom Color Slots (FIFO Auto-Overwrite) */}
      <div className="slots-row">
        <span className="slots-label">自选色槽 (5格自动覆盖)</span>
        <div className="slots-grid">
          {normalizedSlots.map((slotHex, idx) => {
            const isFilled = /^#[0-9A-F]{6}$/i.test(slotHex);
            const isSelected = !useSystemAccent && isFilled && slotHex.toUpperCase() === hexRgb.toUpperCase();
            return (
              <button
                key={idx}
                type="button"
                className={`color-slot ${isFilled ? 'is-filled' : 'is-empty'} ${isSelected ? 'selected' : ''}`}
                style={isFilled ? { background: slotHex } : undefined}
                disabled={!isFilled}
                title={isFilled ? `应用色槽 ${idx + 1} (${slotHex})` : `空闲色槽 ${idx + 1}`}
                onClick={() => {
                  if (!isFilled) return;
                  if (useSystemAccent) onToggleSystemAccent(false);
                  onChangeArgb(rgbaToArgbHex(slotHex, backdropStyle === 'opaque' ? 255 : alpha255));
                }}
              >
                {!isFilled && <span>{idx + 1}</span>}
              </button>
            );
          })}
        </div>
      </div>
    </div>
  );
};
