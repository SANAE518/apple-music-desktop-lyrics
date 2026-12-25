import React, { useEffect, useState } from 'react';
import { Search, X, Check, Languages } from 'lucide-react';
import type { LyricSearchCandidate, PlaybackSnapshot } from '../types';
import { postToHost } from '../bridge';

interface SearchModalProps {
  open: boolean;
  playback: PlaybackSnapshot | null;
  candidates: LyricSearchCandidate[];
  searching: boolean;
  onSearch: (keyword: string, artist: string) => void;
  onClose: () => void;
}

const SOURCE_LABELS: Record<string, string> = {
  'apple-cache': 'Apple 缓存',
  'amll-db': 'AMLL DB',
  netease: '网易云',
  qq: 'QQ音乐',
  lrclib: 'LRCLIB',
};

function formatDuration(ms: number): string {
  if (!ms || ms <= 0) return '--:--';
  const totalSec = Math.round(ms / 1000);
  const m = Math.floor(totalSec / 60);
  const s = totalSec % 60;
  return `${m}:${s.toString().padStart(2, '0')}`;
}

export const SearchModal: React.FC<SearchModalProps> = ({
  open,
  playback,
  candidates,
  searching,
  onSearch,
  onClose,
}) => {
  const [keyword, setKeyword] = useState('');
  const [artist, setArtist] = useState('');

  useEffect(() => {
    if (open) {
      const t = playback?.title || '';
      const a = playback?.artist || '';
      setKeyword(t);
      setArtist(a);
      if (t) onSearch(t, a);
    }
  }, [open, playback?.songKey]);

  if (!open) return null;

  const handleSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    if (keyword.trim()) onSearch(keyword.trim(), artist.trim());
  };

  const apply = (candidate: LyricSearchCandidate, translationOnly: boolean) => {
    postToHost('apply-candidate', { candidate, translationOnly });
    onClose();
  };

  return (
    <div className="drawer-backdrop" onMouseDown={(e) => e.target === e.currentTarget && onClose()}>
      <div className="search-modal liquid-glass-panel">
        <div className="drawer-header">
          <div className="drawer-title">
            <Search size={15} />
            <span>手动搜索与歌词重匹配</span>
          </div>
          <button className="lg-icon-btn" onClick={onClose}>
            <X size={15} />
          </button>
        </div>

        <form className="search-form" onSubmit={handleSubmit}>
          <input
            type="text"
            placeholder="歌名"
            value={keyword}
            onChange={(e) => setKeyword(e.target.value)}
          />
          <input
            type="text"
            placeholder="歌手（可选）"
            value={artist}
            onChange={(e) => setArtist(e.target.value)}
          />
          <button type="submit" className="primary-btn" disabled={searching}>
            {searching ? '检索中…' : '搜索'}
          </button>
        </form>

        <div className="candidate-list">
          {searching && candidates.length === 0 && (
            <div className="empty-hint">正在并发查询本地缓存、网易云、QQ 音乐与 LRCLIB…</div>
          )}
          {!searching && candidates.length === 0 && (
            <div className="empty-hint">未找到匹配结果，请尝试精简歌名关键词</div>
          )}
          {candidates.map((c) => (
            <div key={`${c.source}-${c.id}`} className="candidate-card">
              <div className="candidate-info">
                <div className="candidate-title">
                  <span className={`source-badge src-${c.source}`}>
                    {SOURCE_LABELS[c.source] || c.source}
                  </span>
                  <span className="cand-name">{c.title}</span>
                </div>
                <div className="candidate-sub">
                  {c.artist}
                  {c.album ? ` · ${c.album}` : ''}
                  {c.durationMs > 0 ? ` · ${formatDuration(c.durationMs)}` : ''}
                </div>
                {c.preview && <div className="candidate-preview">{c.preview}</div>}
              </div>

              <div className="candidate-actions">
                <button
                  className="mini-action primary"
                  onClick={() => apply(c, false)}
                  title="用此源替换全部歌词"
                >
                  <Check size={12} /> 应用
                </button>
                <button
                  className="mini-action"
                  onClick={() => apply(c, true)}
                  title="保留当前 Apple 逐字轴，仅合并此源的中文翻译"
                >
                  <Languages size={12} /> 仅补译
                </button>
              </div>
            </div>
          ))}
        </div>
      </div>
    </div>
  );
};
