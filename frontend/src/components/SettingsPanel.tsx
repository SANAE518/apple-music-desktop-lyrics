import React, { useEffect, useState } from 'react';
import {
  X,
  Pin,
  Lock,
  Sparkles,
  Zap,
  Trash2,
  RotateCcw,
  Download,
  Upload,
  ShieldCheck,
  ExternalLink,
  Unlink,
  AlertTriangle,
  Activity,
} from 'lucide-react';
import {
  formatBytes,
  getActiveArgb,
  type AnimationMode,
  type AppConfig,
  type AutoCalibrationStatus,
  type BackdropStyle,
  type CacheStats,
  type LayoutMode,
  type PlaybackSnapshot,
} from '../types';
import { postToHost } from '../bridge';
import { clearRomajiCache } from '../services/romajiService';
import { ColorWheelPicker } from './ColorWheelPicker';

interface SettingsPanelProps {
  open: boolean;
  config: AppConfig;
  playback: PlaybackSnapshot | null;
  cacheStats: CacheStats;
  autoCalStatus: AutoCalibrationStatus | null;
  onClose: () => void;
}

const BACKDROP_OPTIONS: { id: BackdropStyle; label: string }[] = [
  { id: 'normal', label: '正常' },
  { id: 'clear', label: '透明' },
  { id: 'opaque', label: '不透明' },
  { id: 'blur', label: '模糊' },
  { id: 'acrylic', label: '亚克力' },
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

export const SettingsPanel: React.FC<SettingsPanelProps> = ({
  open,
  config,
  playback,
  cacheStats,
  autoCalStatus,
  onClose,
}) => {
  const [confirmMode, setConfirmMode] = useState<'none' | 'clear-cache' | 'reset-all'>('none');
  const [resetTrackRecords, setResetTrackRecords] = useState(false);
  const [showManualToken, setShowManualToken] = useState(false);
  const [manualTokenInput, setManualTokenInput] = useState('');

  useEffect(() => {
    if (open) {
      postToHost('get-cache-stats');
      setConfirmMode('none');
      setResetTrackRecords(false);
    }
  }, [open]);

  if (!open) return null;

  const activeArgb = getActiveArgb(config);
  const showColorCustomizer =
    config.backdropStyle === 'opaque' ||
    config.backdropStyle === 'blur' ||
    config.backdropStyle === 'acrylic';

  const songKey = playback?.songKey || '';
  const currentSongOffset = songKey ? config.songOffsetsMs[songKey] || 0 : 0;

  const patch = (obj: Record<string, unknown>) => postToHost('update-config', obj);

  const handleConfirmClearCache = () => {
    clearRomajiCache();
    postToHost('clear-cache', { resetTrackRecords });
    setConfirmMode('none');
  };

  const handleConfirmResetAll = () => {
    postToHost('reset-all-settings');
    setConfirmMode('none');
  };

  const handleSaveManualToken = () => {
    if (!manualTokenInput.trim()) return;
    postToHost('set-apple-token', { token: manualTokenInput.trim() });
    setManualTokenInput('');
    setShowManualToken(false);
  };

  return (
    <div className="drawer-backdrop" onMouseDown={(e) => e.target === e.currentTarget && onClose()}>
      <div className="settings-drawer liquid-glass-panel">
        <div className="drawer-header">
          <div className="drawer-title">
            <Sparkles size={15} />
            <span>桌面歌词设置</span>
          </div>
          <button className="lg-icon-btn" onClick={onClose}>
            <X size={15} />
          </button>
        </div>

        <div className="drawer-body">
          {/* Section 1: Dual Animation Mode & Delay Calibration */}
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
                <span>全局延迟微调（默认 0ms 已校准）</span>
                <span>{config.globalOffsetMs >= 0 ? `+${config.globalOffsetMs}` : config.globalOffsetMs}ms</span>
              </div>
              <input
                type="range"
                min={-3000}
                max={3000}
                step={50}
                value={config.globalOffsetMs}
                onChange={(e) => patch({ globalOffsetMs: Number(e.target.value) })}
              />
            </div>

            {playback?.hasSession && playback.title && (
              <div className="slider-row">
                <div className="slider-label">
                  <span className="ellipsis-label" title={playback.title}>
                    当前单曲专属偏移（{playback.title}）
                  </span>
                  <span>
                    {currentSongOffset >= 0 ? `+${currentSongOffset}` : currentSongOffset}ms
                  </span>
                </div>
                <input
                  type="range"
                  min={-3000}
                  max={3000}
                  step={50}
                  value={currentSongOffset}
                  onChange={(e) => postToHost('set-song-offset', { offsetMs: Number(e.target.value) })}
                />
              </div>
            )}

            {/* Local Audio-to-Lyrics Auto-Calibration (100% local WASAPI loopback, zero network) */}
            <div className="token-box">
              <div className="toggle-row">
                <span className="token-title">
                  <Activity size={12} /> 本地自动识别歌词与歌曲延迟
                </span>
                <input
                  type="checkbox"
                  checked={config.autoCalibrateLatency !== false}
                  onChange={(e) => patch({ autoCalibrateLatency: e.target.checked })}
                />
              </div>
              <div className="token-desc">
                {autoCalStatus?.message
                  ? autoCalStatus.message
                  : '切歌后通过本机音频环回分析人声包络与歌词区间相关性，自动估算并保存单曲偏移（纯本地运算，不上传任何音频）。'}
              </div>
              <div className="btn-row">
                <button
                  type="button"
                  className="mini-action primary"
                  onClick={() => postToHost('run-auto-calibration')}
                >
                  <Activity size={12} /> 立即校准当前歌曲
                </button>
              </div>
            </div>
          </section>

          {/* Section 2: 5 Backdrop Styles & Custom Color Wheel (Section 2.4.1 & 2.4.2 & 2.5) */}
          <section className="settings-section">
            <h4>背景材质样式</h4>
            <div className="segmented-grid cols-5">
              {BACKDROP_OPTIONS.map((b) => (
                <button
                  key={b.id}
                  className={`seg-btn ${config.backdropStyle === b.id ? 'active' : ''}`}
                  onClick={() => patch({ backdropStyle: b.id })}
                >
                  {b.label}
                </button>
              ))}
            </div>

            {showColorCustomizer && (
              <ColorWheelPicker
                backdropStyle={config.backdropStyle}
                activeArgb={activeArgb}
                useSystemAccent={config.useSystemAccent}
                systemAccentHex={config.systemAccentHex || '#0078D4'}
                customColorSlots={config.customColorSlots || ['', '', '', '', '']}
                onChangeArgb={(nextArgb) => patch({ activeArgb: nextArgb })}
                onToggleSystemAccent={(enable) => patch({ useSystemAccent: enable })}
                onSaveColorSlot={(hexRgb) => postToHost('save-color-slot', { hexRgb })}
              />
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

          {/* Section 4: Lyrics Typography & Multi-Source + Official Apple API (Section 2.2) */}
          <section className="settings-section">
            <h4>歌词排版与多源检索</h4>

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
              <span>切歌自动并发检索（AMLL / 网易云 / QQ / LRCLIB）</span>
              <input
                type="checkbox"
                checked={config.enableOnlineComplement}
                onChange={(e) => patch({ enableOnlineComplement: e.target.checked })}
              />
            </div>

            <div className="toggle-row">
              <span>日语歌曲本地罗马音兜底</span>
              <input
                type="checkbox"
                checked={config.autoRomajiFallback}
                onChange={(e) => patch({ autoRomajiFallback: e.target.checked })}
              />
            </div>

            {/* Zero-Risk Apple Account Safety Mode (No embedded WebView Apple ID login!) */}
            <div className="token-box">
              <div className="token-header">
                <span className="token-title">
                  <ShieldCheck size={13} /> Apple 账号零风控安全策略
                </span>
                <span className="token-status connected">
                  {config.hasAppleMusicToken ? '浏览器凭证已连' : '免登录零风控'}
                </span>
              </div>
              <div className="token-desc">
                为防止 Apple ID 触发风控或封号，本程序<strong>绝不内置网页登录 Apple 账号</strong>。默认通过 AMLL 社区逐字库 + 网易云/QQ/LRCLIB + 官方客户端本地缓存只读监听实现全自动零风控切歌出词。
              </div>
              <div className="btn-row">
                <button
                  type="button"
                  className="mini-action"
                  onClick={() => postToHost('open-apple-browser')}
                  title="仅调用您日常使用的系统默认浏览器打开官网，避免第三方内置容器触发风控"
                >
                  <ExternalLink size={12} /> 用系统浏览器打开官网
                </button>
                <button
                  type="button"
                  className="mini-action"
                  onClick={() => setShowManualToken((v) => !v)}
                >
                  {showManualToken ? '收起手动凭证' : '高级：手动粘贴只读凭证'}
                </button>
                {config.hasAppleMusicToken && (
                  <button
                    type="button"
                    className="mini-action danger-ghost"
                    onClick={() => postToHost('clear-apple-token')}
                  >
                    <Unlink size={12} /> 断开凭证
                  </button>
                )}
              </div>
              {showManualToken && (
                <>
                  <div className="token-desc">
                    仅建议在您日常受信任的浏览器中已正常登录 music.apple.com 时，手动复制 Cookie 中的 media-user-token 粘贴到下方；本程序已内置 6 秒节流与本地永久缓存，不会高频请求接口。
                  </div>
                  <div className="manual-token-row">
                    <input
                      type="password"
                      placeholder="粘贴日常浏览器中的 media-user-token"
                      value={manualTokenInput}
                      onChange={(e) => setManualTokenInput(e.target.value)}
                    />
                    <button type="button" className="mini-action primary" onClick={handleSaveManualToken}>
                      保存
                    </button>
                  </div>
                </>
              )}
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

          {/* Section 5: Config Backup & Cache Management (Section 2.6) */}
          <section className="settings-section">
            <h4>备份、缓存与维护</h4>
            <div className="maintenance-row">
              <div className="maint-meta">
                <span>配置自动滚动备份</span>
                <small>本地已保留 {cacheStats.backupCount} / 5 份自动备份，损坏时自动恢复</small>
              </div>
              <div className="btn-row">
                <button type="button" className="mini-action" onClick={() => postToHost('export-config')}>
                  <Download size={12} /> 导出
                </button>
                <button type="button" className="mini-action" onClick={() => postToHost('import-config')}>
                  <Upload size={12} /> 导入
                </button>
              </div>
            </div>

            <div className="maintenance-row">
              <div className="maint-meta">
                <span>本地歌词与检索缓存</span>
                <small>当前占用：{formatBytes(cacheStats.cacheBytes)}（保留核心配置）</small>
              </div>
              <button
                type="button"
                className="mini-action"
                onClick={() => setConfirmMode('clear-cache')}
              >
                <Trash2 size={12} /> 清除缓存
              </button>
            </div>
          </section>

          {/* Section 6: Global Hotkeys Reference */}
          <section className="settings-section hotkeys-box">
            <h4>全局快捷键</h4>
            <div className="hotkey-item"><span>锁定 / 解锁鼠标穿透</span><kbd>Ctrl + Alt + L</kbd></div>
            <div className="hotkey-item"><span>切换左侧 / 右侧停靠</span><kbd>Ctrl + Alt + ← / →</kbd></div>
            <div className="hotkey-item"><span>循环切换 5 种背景材质</span><kbd>Ctrl + Alt + B</kbd></div>
            <div className="hotkey-item"><span>显示 / 隐藏歌词窗口</span><kbd>Ctrl + Alt + H</kbd></div>
          </section>

          {/* Section 7: Danger Zone — Reset All Settings (Section 2.6) */}
          <section className="settings-section danger-zone">
            <h4>危险操作区</h4>
            <div className="maintenance-row">
              <div className="maint-meta">
                <span>重置所有设置</span>
                <small>自动备份当前配置后，将全部参数恢复为出厂默认值</small>
              </div>
              <button
                type="button"
                className="mini-action danger"
                onClick={() => setConfirmMode('reset-all')}
              >
                <RotateCcw size={12} /> 重置所有设置
              </button>
            </div>
          </section>
        </div>

        {/* Secondary Confirmation Dialogs */}
        {confirmMode === 'clear-cache' && (
          <div className="confirm-overlay" onMouseDown={(e) => e.target === e.currentTarget && setConfirmMode('none')}>
            <div className="confirm-card liquid-glass-panel">
              <div className="confirm-title">
                <Trash2 size={15} /> 确认清除本地缓存？
              </div>
              <p className="confirm-text">
                将清理已缓存的歌词文件、检索映射与临时罗马音缓存（当前 {formatBytes(cacheStats.cacheBytes)}），不会删除窗口位置、背景材质、自定义色调与 5 个色槽等核心配置。清理后会自动为当前歌曲重新获取歌词。
              </p>
              <label className="confirm-check">
                <input
                  type="checkbox"
                  checked={resetTrackRecords}
                  onChange={(e) => setResetTrackRecords(e.target.checked)}
                />
                <span>同时重置单曲手动匹配与单曲延迟偏移记录</span>
              </label>
              <div className="confirm-actions">
                <button type="button" className="mini-action" onClick={() => setConfirmMode('none')}>
                  取消
                </button>
                <button type="button" className="mini-action primary" onClick={handleConfirmClearCache}>
                  确认清除
                </button>
              </div>
            </div>
          </div>
        )}

        {confirmMode === 'reset-all' && (
          <div className="confirm-overlay" onMouseDown={(e) => e.target === e.currentTarget && setConfirmMode('none')}>
            <div className="confirm-card liquid-glass-panel">
              <div className="confirm-title danger-text">
                <AlertTriangle size={15} /> 确认重置所有设置？
              </div>
              <p className="confirm-text">
                操作前会自动备份一份当前配置快照。确认后将立即恢复窗口停靠布局与尺寸、背景材质、自定义色调与 5 个色槽、动效模式、全局与单曲偏移及发音/翻译开关至出厂默认状态。
              </p>
              <div className="confirm-actions">
                <button type="button" className="mini-action" onClick={() => setConfirmMode('none')}>
                  取消
                </button>
                <button type="button" className="mini-action danger" onClick={handleConfirmResetAll}>
                  确认重置
                </button>
              </div>
            </div>
          </div>
        )}
      </div>
    </div>
  );
};
