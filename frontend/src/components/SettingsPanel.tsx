import React from 'react';
import { X, Pin, Lock, Sparkles, Zap } from 'lucide-react';
import {
  argbHexToRgba,
  getActiveArgb,
  rgbaToArgbHex,
  type AnimationMode,
  type AppConfig,
  type BackdropStyle,
  type LayoutMode,
} from '../types';
import { postToHost } from '../bridge';

interface SettingsPanelProps {
  open: boolean;
  config: AppConfig;
  onClose: () => void;
}

const BACKDROP_OPTIONS: { id: BackdropStyle; label: string; sub: string }[] = [
  { id: 'normal', label: '正常', sub: 'Normal' },
  { id: 'clear', label: '透明', sub: 'Clear' },
  { id: 'opaque', label: '不透明', sub: 'Opaque' },
  { id: 'blur', label: '模糊', sub: 'Blur' },
  { id: 'acrylic', label: '亚克力', sub: 'Acrylic' },
];

const LAYOUT_OPTIONS: { id: LayoutMode; label: string }[] = [
  { id: 'dock-left', label: '左侧停靠' },
  { id: 'dock-right', label: '右侧停靠' },
  { id: 'floating', label: '自由浮动' },
];

const ANIM_OPTIONS: { id: AnimationMode; label: string; desc: string }[] = [
  { id: 'fluid', label: 'Apple 流体动效', desc: '逐字渐变 · 弹簧滚动 · 景深模糊' },
  { id: 'smooth', label: '平稳无跳动', desc: '零模糊 · 极低 GPU 占用' },
];

const COLOR_PRESETS = ['#18181C', '#0B1020', '#1E1428', '#11221B', '#281518', '#000000'];

export const SettingsPanel: React.FC<SettingsPanelProps> = ({ open, config, onClose }) => {
  if (!open) return null;

  const activeArgb = getActiveArgb(config);
  const { hexRgb, alpha255 } = argbHexToRgba(activeArgb);

  const patch = (obj: Record<string, unknown>) => postToHost('update-config', obj);

  return (
    <div className="drawer-backdrop" onMouseDown={(e) => e.target === e.currentTarget && onClose()}>
      <div className="settings-drawer liquid-glass-panel">
        <div className="drawer-header">
          <div className="drawer-title">
            <Sparkles size={15} />
            <span>桌面歌词设置 · Liquid Glass</span>
          </div>
          <button className="lg-icon-btn" onClick={onClose}>
            <X size={15} />
          </button>
        </div>

        <div className="drawer-body">
          {/* Section 1: Dual Animation Mode & Delay Calibration (v1.1) */}
          <section className="settings-section">
            <h4>动效模式与延迟校准</h4>
            <div className="segmented-grid cols-2">
              {ANIM_OPTIONS.map((opt) => (
                <button
                  key={opt.id}
                  className={`seg-btn stack left-align ${config.animationMode === opt.id ? 'active' : ''}`}
                  onClick={() => patch({ animationMode: opt.id })}
                >
                  <span className="seg-title-row">
                    {opt.id === 'fluid' ? <Sparkles size={12} /> : <Zap size={12} />}
                    {opt.label}
                  </span>
                  <small>{opt.desc}</small>
                </button>
              ))}
            </div>

            <div className="slider-row">
              <div className="slider-label">
                <span>全局延迟微调（已内置 SMTC 校准，默认 0ms）</span>
                <span>{config.globalOffsetMs >= 0 ? `+${config.globalOffsetMs}` : config.globalOffsetMs}ms</span>
              </div>
              <input
                type="range"
                min={-2000}
                max={2000}
                step={50}
                value={config.globalOffsetMs}
                onChange={(e) => patch({ globalOffsetMs: Number(e.target.value) })}
              />
            </div>
          </section>

          {/* Section 2: 5 TranslucentTB Backdrop States */}
          <section className="settings-section">
            <h4>背景材质样式（直角无圆角 · 参照 TranslucentTB 五态）</h4>
            <div className="segmented-grid cols-5">
              {BACKDROP_OPTIONS.map((b) => (
                <button
                  key={b.id}
                  className={`seg-btn stack ${config.backdropStyle === b.id ? 'active' : ''}`}
                  onClick={() => patch({ backdropStyle: b.id })}
                >
                  <span>{b.label}</span>
                  <small>{b.sub}</small>
                </button>
              ))}
            </div>

            {config.backdropStyle !== 'normal' && (
              <div className="argb-box">
                <div className="argb-row">
                  <span>自定义色调 (ARGB)</span>
                  <div className="color-controls">
                    <input
                      type="color"
                      value={hexRgb}
                      onChange={(e) =>
                        patch({ activeArgb: rgbaToArgbHex(e.target.value, alpha255) })
                      }
                    />
                    <code className="hex-tag">{activeArgb}</code>
                  </div>
                </div>

                <div className="swatch-row">
                  {COLOR_PRESETS.map((preset) => (
                    <button
                      key={preset}
                      className={`swatch ${hexRgb.toUpperCase() === preset ? 'selected' : ''}`}
                      style={{ background: preset }}
                      onClick={() => patch({ activeArgb: rgbaToArgbHex(preset, alpha255) })}
                      title={preset}
                    />
                  ))}
                </div>

                {config.backdropStyle !== 'opaque' && (
                  <div className="slider-row">
                    <div className="slider-label">
                      <span>Alpha 透明度</span>
                      <span>{Math.round((alpha255 / 255) * 100)}% ({alpha255})</span>
                    </div>
                    <input
                      type="range"
                      min={config.backdropStyle === 'clear' ? 0 : 10}
                      max={255}
                      value={alpha255}
                      onChange={(e) =>
                        patch({ activeArgb: rgbaToArgbHex(hexRgb, Number(e.target.value)) })
                      }
                    />
                  </div>
                )}
              </div>
            )}

            <div className="slider-row">
              <div className="slider-label">
                <span>文字投影强度（透明模式推荐 70%–120%）</span>
                <span>{Math.round(config.textShadowIntensity * 100)}%</span>
              </div>
              <input
                type="range"
                min={0}
                max={1.5}
                step={0.05}
                value={config.textShadowIntensity}
                onChange={(e) => patch({ textShadowIntensity: Number(e.target.value) })}
              />
            </div>
          </section>

          {/* Section 3: Layout & Docking */}
          <section className="settings-section">
            <h4>窗口布局与停靠</h4>
            <div className="segmented-grid cols-3">
              {LAYOUT_OPTIONS.map((opt) => (
                <button
                  key={opt.id}
                  className={`seg-btn ${config.layoutMode === opt.id ? 'active' : ''}`}
                  onClick={() => patch({ layoutMode: opt.id })}
                >
                  {opt.label}
                </button>
              ))}
            </div>

            {config.layoutMode !== 'floating' && (
              <div className="slider-row">
                <div className="slider-label">
                  <span>停靠宽度占比</span>
                  <span>{Math.round(config.dockWidthPercent)}%</span>
                </div>
                <input
                  type="range"
                  min={18}
                  max={35}
                  step={1}
                  value={config.dockWidthPercent}
                  onChange={(e) => patch({ dockWidthPercent: Number(e.target.value) })}
                />
              </div>
            )}

            <div className="toggle-row">
              <span>窗口置顶</span>
              <button
                className={`switch-btn ${config.alwaysOnTop ? 'on' : ''}`}
                onClick={() => patch({ alwaysOnTop: !config.alwaysOnTop })}
              >
                <Pin size={12} /> {config.alwaysOnTop ? '已置顶' : '未置顶'}
              </button>
            </div>

            <div className="toggle-row">
              <span>锁定鼠标穿透 (Ctrl+Alt+L)</span>
              <button
                className={`switch-btn ${config.clickThrough ? 'on' : ''}`}
                onClick={() => postToHost('toggle-click-through')}
              >
                <Lock size={12} /> {config.clickThrough ? '已锁定' : '点击锁定'}
              </button>
            </div>
          </section>

          {/* Section 4: Lyrics Typography & Sources */}
          <section className="settings-section">
            <h4>歌词排版与多源补全</h4>

            <div className="slider-row">
              <div className="slider-label">
                <span>主歌词字号</span>
                <span>{config.fontSize}px</span>
              </div>
              <input
                type="range"
                min={16}
                max={40}
                value={config.fontSize}
                onChange={(e) => patch({ fontSize: Number(e.target.value) })}
              />
            </div>

            <div className="toggle-row">
              <span>对齐方式（自动按左/右屏镜像）</span>
              <div className="mini-seg">
                <button
                  className={config.textAlign === 'auto' ? 'active' : ''}
                  onClick={() => patch({ textAlign: 'auto' })}
                  title="左半屏主左副右，右半屏主右副左"
                >
                  自动
                </button>
                <button
                  className={config.textAlign === 'left' ? 'active' : ''}
                  onClick={() => patch({ textAlign: 'left' })}
                >
                  左
                </button>
                <button
                  className={config.textAlign === 'center' ? 'active' : ''}
                  onClick={() => patch({ textAlign: 'center' })}
                >
                  中
                </button>
                <button
                  className={config.textAlign === 'right' ? 'active' : ''}
                  onClick={() => patch({ textAlign: 'right' })}
                >
                  右
                </button>
              </div>
            </div>

            {config.animationMode === 'fluid' && (
              <>
                <div className="toggle-row">
                  <span>非当前行景深模糊</span>
                  <input
                    type="checkbox"
                    checked={config.enableBlurDepth}
                    onChange={(e) => patch({ enableBlurDepth: e.target.checked })}
                  />
                </div>
                <div className="toggle-row">
                  <span>弹簧阻尼物理滚动</span>
                  <input
                    type="checkbox"
                    checked={config.enableSpring}
                    onChange={(e) => patch({ enableSpring: e.target.checked })}
                  />
                </div>
              </>
            )}

            <div className="toggle-row">
              <span>在线多源检索与译文补全（AMLL / 网易云 / QQ / LRCLIB）</span>
              <input
                type="checkbox"
                checked={config.enableOnlineComplement}
                onChange={(e) => patch({ enableOnlineComplement: e.target.checked })}
              />
            </div>

            <div className="toggle-row">
              <span>日语歌曲本地罗马音兜底 (Kuroshiro)</span>
              <input
                type="checkbox"
                checked={config.autoRomajiFallback}
                onChange={(e) => patch({ autoRomajiFallback: e.target.checked })}
              />
            </div>

            <div className="toggle-row">
              <span>Windows 开机自动启动</span>
              <input
                type="checkbox"
                checked={config.autoStart}
                onChange={(e) => patch({ autoStart: e.target.checked })}
              />
            </div>
          </section>

          {/* Section 5: Global Hotkeys Reference */}
          <section className="settings-section hotkeys-box">
            <h4>全局快捷键</h4>
            <div className="hotkey-item"><span>锁定 / 解锁鼠标穿透</span><kbd>Ctrl + Alt + L</kbd></div>
            <div className="hotkey-item"><span>切换左侧 / 右侧停靠</span><kbd>Ctrl + Alt + ← / →</kbd></div>
            <div className="hotkey-item"><span>循环切换 5 种背景材质</span><kbd>Ctrl + Alt + B</kbd></div>
            <div className="hotkey-item"><span>显示 / 隐藏歌词窗口</span><kbd>Ctrl + Alt + H</kbd></div>
          </section>
        </div>
      </div>
    </div>
  );
};
