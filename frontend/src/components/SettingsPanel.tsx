import React, { useEffect, useState } from 'react';
import {
  Pin,
  Lock,
  Sparkles,
  Zap,
  Trash2,
  RotateCcw,
  Download,
  Upload,
  ShieldCheck,
  LogIn,
  CheckCircle2,
  Unlink,
  AlertTriangle,
  Activity,
  Rewind,
  Check,
  FastForward,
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
import { ToggleSwitch } from './ToggleSwitch';

export type SettingsCategory = 'appearance' | 'lyrics' | 'sources' | 'maintenance';

interface SettingsPanelProps {
  activeCategory: SettingsCategory;
  config: AppConfig;
  playback: PlaybackSnapshot | null;
  cacheStats: CacheStats;
  autoCalStatus: AutoCalibrationStatus | null;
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

function calcPercent(value: number, min: number, max: number): number {
  if (max <= min) return 0;
  const clamped = Math.max(min, Math.min(max, value));
  return Math.round(((clamped - min) / (max - min)) * 100);
}

export const SettingsPanel: React.FC<SettingsPanelProps> = ({
  activeCategory,
  config,
  playback,
  cacheStats,
  autoCalStatus,
}) => {
  const [confirmMode, setConfirmMode] = useState<'none' | 'clear-cache' | 'reset-all'>('none');
  const [resetTrackRecords, setResetTrackRecords] = useState(false);
  const [showManualToken, setShowManualToken] = useState(false);
  const [manualTokenInput, setManualTokenInput] = useState('');

  useEffect(() => {
    postToHost('get-cache-stats');
  }, []);

  const activeArgb = getActiveArgb(config);
  const currentBlurStrength = Math.max(
    0,
    Math.min(100, Math.round(config.blurStrength ?? 50))
  );
  const blurStrengthLabel =
    currentBlurStrength <= 5
      ? '清透无模糊'
      : currentBlurStrength <= 25
        ? '轻微模糊'
        : currentBlurStrength <= 65
          ? '标准毛玻璃'
          : currentBlurStrength <= 85
            ? '深厚磨砂'
            : '强雾化';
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

  const canShowFeedback =
    Boolean(playback?.hasSession && playback.title) &&
    autoCalStatus?.state !== 'listening' &&
    Boolean(
      autoCalStatus?.canFeedback ||
        autoCalStatus?.state === 'calibrated' ||
        autoCalStatus?.state === 'low-confidence'
    );

  const storefrontLabel = config.appleStorefront
    ? `商店区 ${config.appleStorefront.toUpperCase()}`
    : '自动识别商店区';

  return (
    <div className="settings-standalone-shell" data-category={activeCategory}>
      <div className="settings-standalone-body" key={activeCategory}>
        {activeCategory === 'appearance' && (
          <>
            <section className="settings-card">
              <div className="settings-card-head">
                <h4>背景材质</h4>
                <span className="settings-card-sub">调整主歌词窗口的底色与通透效果</span>
              </div>

              <div className="segmented-grid cols-5">
                {BACKDROP_OPTIONS.map((b) => (
                  <button
                    key={b.id}
                    type="button"
                    className={`seg-btn ${config.backdropStyle === b.id ? 'active' : ''}`}
                    onClick={() => patch({ backdropStyle: b.id })}
                  >
                    {b.label}
                  </button>
                ))}
              </div>

              {config.backdropStyle === 'blur' && (
                <div className="slider-row blur-strength-row">
                  <div className="slider-label">
                    <span>模糊程度</span>
                    <span className="slider-val-badge">
                      {currentBlurStrength}% · {blurStrengthLabel}
                    </span>
                  </div>
                  <input
                    type="range"
                    min={0}
                    max={100}
                    step={5}
                    style={{ ['--pct' as string]: `${currentBlurStrength}%` }}
                    value={currentBlurStrength}
                    onChange={(e) => patch({ blurStrength: Number(e.target.value) })}
                  />
                  <div className="slider-ticks">
                    <span>清透</span>
                    <span>标准</span>
                    <span>强磨砂</span>
                  </div>
                </div>
              )}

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
                  <span>文字投影强度</span>
                  <span className="slider-val-badge">
                    {Math.round(config.textShadowIntensity * 100)}%
                  </span>
                </div>
                <input
                  type="range"
                  min={0}
                  max={1.5}
                  step={0.05}
                  style={{
                    ['--pct' as string]: `${calcPercent(config.textShadowIntensity, 0, 1.5)}%`,
                  }}
                  value={config.textShadowIntensity}
                  onChange={(e) => patch({ textShadowIntensity: Number(e.target.value) })}
                />
                <div className="slider-ticks">
                  <span>无投影</span>
                  <span>透明模式推荐 70%–120%</span>
                  <span>强轮廓</span>
                </div>
              </div>
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>窗口布局与置顶</h4>
                <span className="settings-card-sub">控制桌面歌词停靠方式与交互锁定</span>
              </div>

              <div className="segmented-grid cols-3">
                {LAYOUT_OPTIONS.map((opt) => (
                  <button
                    key={opt.id}
                    type="button"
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
                    <span className="slider-val-badge">
                      {Math.round(config.dockWidthPercent)}%
                    </span>
                  </div>
                  <input
                    type="range"
                    min={18}
                    max={35}
                    step={1}
                    style={{
                      ['--pct' as string]: `${calcPercent(config.dockWidthPercent, 18, 35)}%`,
                    }}
                    value={config.dockWidthPercent}
                    onChange={(e) => patch({ dockWidthPercent: Number(e.target.value) })}
                  />
                </div>
              )}

              <div className="settings-rows">
                <div className="setting-row">
                  <div className="setting-meta">
                    <div className="setting-title">
                      <Pin size={13} />
                      <span>窗口置顶</span>
                    </div>
                    <div className="setting-desc">让主歌词窗口始终显示在其他应用上方</div>
                  </div>
                  <ToggleSwitch
                    checked={config.alwaysOnTop}
                    onChange={(next) => patch({ alwaysOnTop: next })}
                    ariaLabel="窗口置顶"
                  />
                </div>

                <div className="setting-row">
                  <div className="setting-meta">
                    <div className="setting-title">
                      <Lock size={13} />
                      <span>锁定鼠标穿透</span>
                    </div>
                    <div className="setting-desc">锁定后可通过系统托盘右键菜单解锁</div>
                  </div>
                  <ToggleSwitch
                    checked={config.clickThrough}
                    onChange={() => postToHost('toggle-click-through')}
                    ariaLabel="锁定鼠标穿透"
                  />
                </div>
              </div>
            </section>
          </>
        )}

        {activeCategory === 'lyrics' && (
          <>
            <section className="settings-card">
              <div className="settings-card-head">
                <h4>动效模式与延迟校准</h4>
                <span className="settings-card-sub">调校逐字滚动质感与歌曲歌词同步偏移</span>
              </div>

              <div className="segmented-grid cols-2">
                {ANIM_OPTIONS.map((opt) => (
                  <button
                    key={opt.id}
                    type="button"
                    className={`seg-btn stack left-align ${
                      config.animationMode === opt.id ? 'active' : ''
                    }`}
                    onClick={() => patch({ animationMode: opt.id })}
                  >
                    <span className="seg-title-row">
                      {opt.id === 'fluid' ? <Sparkles size={13} /> : <Zap size={13} />}
                      {opt.label}
                    </span>
                    <small>{opt.desc}</small>
                  </button>
                ))}
              </div>

              <div className="setting-row compact">
                <div className="setting-meta">
                  <div className="setting-title">渲染刷新率模式</div>
                  <div className="setting-desc">
                    60Hz 降低显卡占用；120Hz 释放高刷屏超细腻逐字扫光与弹簧滚动
                  </div>
                </div>
                <div className="mini-seg" role="group" aria-label="渲染刷新率模式">
                  <button
                    type="button"
                    data-fps-mode="60"
                    className={(config.frameRateMode ?? 60) === 60 ? 'active' : ''}
                    onClick={() => patch({ frameRateMode: 60 })}
                  >
                    60Hz
                  </button>
                  <button
                    type="button"
                    data-fps-mode="120"
                    className={config.frameRateMode === 120 ? 'active' : ''}
                    onClick={() => patch({ frameRateMode: 120 })}
                  >
                    120Hz
                  </button>
                </div>
              </div>

              <div className="slider-row">
                <div className="slider-label">
                  <span>全局延迟微调（默认 0ms 已校准）</span>
                  <span className="slider-val-badge">
                    {config.globalOffsetMs >= 0 ? `+${config.globalOffsetMs}` : config.globalOffsetMs}ms
                  </span>
                </div>
                <input
                  type="range"
                  min={-3000}
                  max={3000}
                  step={50}
                  style={{
                    ['--pct' as string]: `${calcPercent(config.globalOffsetMs, -3000, 3000)}%`,
                  }}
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
                    <span className="slider-val-badge">
                      {currentSongOffset >= 0 ? `+${currentSongOffset}` : currentSongOffset}ms
                    </span>
                  </div>
                  <input
                    type="range"
                    min={-3000}
                    max={3000}
                    step={50}
                    style={{
                      ['--pct' as string]: `${calcPercent(currentSongOffset, -3000, 3000)}%`,
                    }}
                    value={currentSongOffset}
                    onChange={(e) =>
                      postToHost('set-song-offset', { offsetMs: Number(e.target.value) })
                    }
                  />
                </div>
              )}
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>本地自动延迟识别</h4>
                <span className="settings-card-sub">基于本机回环音频人声包络与歌词区间比对</span>
              </div>

              <div className="setting-row">
                <div className="setting-meta">
                  <div className="setting-title">
                    <Activity size={13} />
                    <span>自动识别歌词与歌曲延迟</span>
                  </div>
                  <div className="setting-desc">
                    {autoCalStatus?.message || '切歌后自动估算并记住当前歌曲偏移，全程纯本地运算。'}
                  </div>
                </div>
                <ToggleSwitch
                  checked={config.autoCalibrateLatency !== false}
                  onChange={(next) => patch({ autoCalibrateLatency: next })}
                  ariaLabel="本地自动识别歌词与歌曲延迟"
                />
              </div>

              <div className="btn-row">
                <button
                  type="button"
                  className="mini-action primary"
                  onClick={() => postToHost('run-auto-calibration')}
                >
                  <Activity size={13} /> 立即校准当前歌曲
                </button>
              </div>

              {canShowFeedback && (
                <div className="delay-feedback-block">
                  <div className="feedback-prompt">
                    校准结果体验如何？点击可即时微调并供跨曲目自适应学习：
                  </div>
                  <div className="feedback-row">
                    <button
                      type="button"
                      className={`feedback-btn ${
                        autoCalStatus?.feedbackState === 'faster' ? 'active-warn' : ''
                      }`}
                      onClick={() => postToHost('delay-feedback', { action: 'faster' })}
                      title="歌词提前出现：立即向负方向步进 -150ms，可连点微调"
                    >
                      <Rewind size={13} /> 偏快了
                    </button>
                    <button
                      type="button"
                      className={`feedback-btn ${
                        autoCalStatus?.feedbackState === 'accurate' ? 'active-good' : ''
                      }`}
                      onClick={() => postToHost('delay-feedback', { action: 'accurate' })}
                      title="锁定当前单曲偏移为高置信度已验证值"
                    >
                      <Check size={13} /> 很准确
                    </button>
                    <button
                      type="button"
                      className={`feedback-btn ${
                        autoCalStatus?.feedbackState === 'slower' ? 'active-warn' : ''
                      }`}
                      onClick={() => postToHost('delay-feedback', { action: 'slower' })}
                      title="歌词滞后出现：立即向正方向步进 +150ms，可连点微调"
                    >
                      <FastForward size={13} /> 偏慢了
                    </button>
                  </div>
                  {(autoCalStatus?.feedbackMessage || (autoCalStatus?.learnedSamples ?? 0) > 0) && (
                    <div className="feedback-meta">
                      {autoCalStatus?.feedbackMessage
                        ? autoCalStatus.feedbackMessage
                        : `自适应模型已学习 ${autoCalStatus?.learnedSamples} 次（当前音源+设备修正 ${
                            (autoCalStatus?.learnedBiasMs ?? 0) >= 0 ? '+' : ''
                          }${autoCalStatus?.learnedBiasMs ?? 0}ms）`}
                    </div>
                  )}
                </div>
              )}
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>歌词排版与动效细节</h4>
                <span className="settings-card-sub">控制主歌词字号、对齐方向及流体细节</span>
              </div>

              <div className="slider-row">
                <div className="slider-label">
                  <span>主歌词字号</span>
                  <span className="slider-val-badge">{config.fontSize}px</span>
                </div>
                <input
                  type="range"
                  min={16}
                  max={40}
                  style={{
                    ['--pct' as string]: `${calcPercent(config.fontSize, 16, 40)}%`,
                  }}
                  value={config.fontSize}
                  onChange={(e) => patch({ fontSize: Number(e.target.value) })}
                />
              </div>

              <div className="setting-row compact">
                <span className="setting-title">对齐方式（自动按左/右屏镜像）</span>
                <div className="mini-seg">
                  <button
                    type="button"
                    className={config.textAlign === 'auto' ? 'active' : ''}
                    onClick={() => patch({ textAlign: 'auto' })}
                    title="左半屏主左副右，右半屏主右副左"
                  >
                    自动
                  </button>
                  <button
                    type="button"
                    className={config.textAlign === 'left' ? 'active' : ''}
                    onClick={() => patch({ textAlign: 'left' })}
                  >
                    左
                  </button>
                  <button
                    type="button"
                    className={config.textAlign === 'center' ? 'active' : ''}
                    onClick={() => patch({ textAlign: 'center' })}
                  >
                    中
                  </button>
                  <button
                    type="button"
                    className={config.textAlign === 'right' ? 'active' : ''}
                    onClick={() => patch({ textAlign: 'right' })}
                  >
                    右
                  </button>
                </div>
              </div>

              {config.animationMode === 'fluid' && (
                <div className="settings-rows">
                  <div className="setting-row compact">
                    <div className="setting-meta">
                      <div className="setting-title">非当前行景深模糊</div>
                      <div className="setting-desc">让上下未播放行产生柔和的景深层次感</div>
                    </div>
                    <ToggleSwitch
                      checked={config.enableBlurDepth}
                      onChange={(next) => patch({ enableBlurDepth: next })}
                      ariaLabel="非当前行景深模糊"
                    />
                  </div>

                  <div className="setting-row compact">
                    <div className="setting-meta">
                      <div className="setting-title">弹簧阻尼物理滚动</div>
                      <div className="setting-desc">切行时采用弹性缓动平滑过渡</div>
                    </div>
                    <ToggleSwitch
                      checked={config.enableSpring}
                      onChange={(next) => patch({ enableSpring: next })}
                      ariaLabel="弹簧阻尼物理滚动"
                    />
                  </div>
                </div>
              )}
            </section>
          </>
        )}

        {activeCategory === 'sources' && (
          <>
            <section className="settings-card">
              <div className="settings-card-head">
                <h4>Apple Music 官方歌词直连</h4>
                <span className={`token-status ${config.hasAppleMusicToken ? 'connected' : ''}`}>
                  {config.hasAppleMusicToken ? `已登录 · ${storefrontLabel}` : '未登录（多源兜底中）'}
                </span>
              </div>

              <div className="token-desc">
                登录一次即可自动同步商店区并直连官方逐字 / 译文歌词，支持歌名清洗、跨区回退与自动降级。
              </div>

              <div className="btn-row">
                <button
                  type="button"
                  className="mini-action primary"
                  onClick={() => postToHost('open-apple-login')}
                >
                  <LogIn size={13} /> 登录 Apple Music 账号
                </button>
                {config.hasAppleMusicToken && (
                  <>
                    <button
                      type="button"
                      className="mini-action"
                      onClick={() => postToHost('verify-apple-token')}
                    >
                      <CheckCircle2 size={13} /> 检测授权
                    </button>
                    <button
                      type="button"
                      className="mini-action danger-ghost"
                      onClick={() => postToHost('clear-apple-token')}
                    >
                      <Unlink size={13} /> 退出登录
                    </button>
                  </>
                )}
                <button
                  type="button"
                  className="mini-action"
                  onClick={() => setShowManualToken((v) => !v)}
                >
                  {showManualToken ? '收起手动输入' : '手动粘贴凭证'}
                </button>
              </div>

              {showManualToken && (
                <div className="manual-token-row">
                  <input
                    type="password"
                    placeholder="粘贴 music.apple.com 中的 media-user-token"
                    value={manualTokenInput}
                    onChange={(e) => setManualTokenInput(e.target.value)}
                  />
                  <button
                    type="button"
                    className="mini-action primary"
                    onClick={handleSaveManualToken}
                  >
                    保存并验证
                  </button>
                </div>
              )}
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>歌词检索与兜底</h4>
                <span className="settings-card-sub">配置多源在线补充与离线日语罗马音</span>
              </div>

              <div className="settings-rows">
                <div className="setting-row">
                  <div className="setting-meta">
                    <div className="setting-title">切歌自动并发检索</div>
                    <div className="setting-desc">未命中官方直连时并发检索 AMLL / 网易云 / QQ / LRCLIB</div>
                  </div>
                  <ToggleSwitch
                    checked={config.enableOnlineComplement}
                    onChange={(next) => patch({ enableOnlineComplement: next })}
                    ariaLabel="切歌自动并发检索"
                  />
                </div>

                <div className="setting-row">
                  <div className="setting-meta">
                    <div className="setting-title">日语歌曲本地罗马音兜底</div>
                    <div className="setting-desc">离线解析假名并生成罗马音标注，无需外网词典</div>
                  </div>
                  <ToggleSwitch
                    checked={config.autoRomajiFallback}
                    onChange={(next) => patch({ autoRomajiFallback: next })}
                    ariaLabel="日语歌曲本地罗马音兜底"
                  />
                </div>
              </div>
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>系统启动</h4>
                <span className="settings-card-sub">随系统登录自动启动</span>
              </div>

              <div className="setting-row">
                <div className="setting-meta">
                  <div className="setting-title">Windows 开机自动启动</div>
                  <div className="setting-desc">登录 Windows 后自动在后台启动桌面歌词</div>
                </div>
                <ToggleSwitch
                  checked={config.autoStart}
                  onChange={(next) => patch({ autoStart: next })}
                  ariaLabel="Windows 开机自动启动"
                />
              </div>
            </section>
          </>
        )}

        {activeCategory === 'maintenance' && (
          <>
            <section className="settings-card">
              <div className="settings-card-head">
                <h4>配置备份与本地缓存</h4>
                <span className="settings-card-sub">导出配置或清理本地歌词检索数据</span>
              </div>

              <div className="maintenance-row">
                <div className="maint-meta">
                  <span className="setting-title">配置自动滚动备份</span>
                  <small>
                    已保留 {cacheStats.backupCount} / 5 份快照（含延迟学习模型），损坏时自动恢复
                  </small>
                </div>
                <div className="btn-row">
                  <button
                    type="button"
                    className="mini-action"
                    onClick={() => postToHost('export-config')}
                  >
                    <Download size={13} /> 导出
                  </button>
                  <button
                    type="button"
                    className="mini-action"
                    onClick={() => postToHost('import-config')}
                  >
                    <Upload size={13} /> 导入
                  </button>
                </div>
              </div>

              <div className="maintenance-row">
                <div className="maint-meta">
                  <span className="setting-title">本地歌词与检索缓存</span>
                  <small>当前占用 {formatBytes(cacheStats.cacheBytes)}，清理时保留配置与授权</small>
                </div>
                <button
                  type="button"
                  className="mini-action"
                  onClick={() => setConfirmMode('clear-cache')}
                >
                  <Trash2 size={13} /> 清除缓存
                </button>
              </div>
            </section>

            <section className="settings-card">
              <div className="settings-card-head">
                <h4>重置与恢复</h4>
                <span className="settings-card-sub">恢复全部设置至出厂默认值</span>
              </div>
              <div className="maintenance-row">
                <div className="maint-meta">
                  <span className="setting-title">重置所有设置</span>
                  <small>操作前自动备份当前配置，随后重置全部参数与延迟学习记录</small>
                </div>
                <button
                  type="button"
                  className="mini-action"
                  onClick={() => setConfirmMode('reset-all')}
                >
                  <RotateCcw size={13} /> 重置所有设置
                </button>
              </div>
            </section>
          </>
        )}
      </div>

      {/* Secondary Confirmation Dialogs */}
      {confirmMode === 'clear-cache' && (
        <div
          className="confirm-overlay"
          onMouseDown={(e) => e.target === e.currentTarget && setConfirmMode('none')}
        >
          <div className="confirm-card settings-dialog-card">
            <div className="confirm-title">
              <Trash2 size={16} /> 确认清除本地缓存？
            </div>
            <p className="confirm-text">
              将清理已缓存的歌词文件、检索映射与临时罗马音缓存（当前{' '}
              {formatBytes(cacheStats.cacheBytes)}）。窗口设置、自定义色槽与 Apple Music 登录授权不受影响，清理后会为当前歌曲重新获取歌词。
            </p>
            <div className="setting-row compact confirm-toggle-row">
              <span>同时重置单曲手动匹配与单曲延迟偏移记录</span>
              <ToggleSwitch
                checked={resetTrackRecords}
                onChange={setResetTrackRecords}
                ariaLabel="同时重置单曲手动匹配与单曲延迟偏移记录"
              />
            </div>
            <div className="confirm-actions">
              <button
                type="button"
                className="mini-action"
                onClick={() => setConfirmMode('none')}
              >
                取消
              </button>
              <button
                type="button"
                className="mini-action primary"
                onClick={handleConfirmClearCache}
              >
                确认清除
              </button>
            </div>
          </div>
        </div>
      )}

      {confirmMode === 'reset-all' && (
        <div
          className="confirm-overlay"
          onMouseDown={(e) => e.target === e.currentTarget && setConfirmMode('none')}
        >
          <div className="confirm-card settings-dialog-card">
            <div className="confirm-title">
              <AlertTriangle size={16} /> 确认重置所有设置？
            </div>
            <p className="confirm-text">
              操作前会自动备份一份当前配置快照。确认后将恢复窗口布局、背景材质与色槽、动效模式、延迟偏移与学习记录等全部设置至出厂默认状态。
            </p>
            <div className="confirm-actions">
              <button
                type="button"
                className="mini-action"
                onClick={() => setConfirmMode('none')}
              >
                取消
              </button>
              <button
                type="button"
                className="mini-action primary"
                onClick={handleConfirmResetAll}
              >
                确认重置
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  );
};
