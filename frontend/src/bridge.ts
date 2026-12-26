import type { AppConfig, AutoCalibrationStatus, CacheStats, LyricDocumentDto, LyricSearchCandidate, PlaybackSnapshot, SettingsWindowState } from './types';

declare global {
  interface Window {
    chrome?: {
      webview?: {
        postMessage: (msg: unknown) => void;
        addEventListener: (event: string, handler: (e: { data: unknown }) => void) => void;
        removeEventListener: (event: string, handler: (e: { data: unknown }) => void) => void;
      };
    };
  }
}

export type HostMessage =
  | { type: 'config'; payload: AppConfig }
  | { type: 'playback'; payload: PlaybackSnapshot }
  | { type: 'lyrics'; payload: LyricDocumentDto }
  | { type: 'open-settings'; payload: null }
  | { type: 'open-search'; payload: null }
  | { type: 'search-results'; payload: { requestId: string; candidates: LyricSearchCandidate[] } }
  | { type: 'cache-stats'; payload: CacheStats }
  | { type: 'auto-calibration'; payload: AutoCalibrationStatus }
  | { type: 'settings-window-state'; payload: SettingsWindowState }
  | { type: 'toast'; payload: { message: string } };

export function postToHost(type: string, payload?: unknown): void {
  try {
    const webview = window.chrome?.webview;
    if (webview) {
      webview.postMessage({ type, payload: payload ?? null });
    }
  } catch {
    // Ignore transient bridge errors
  }
}

export function subscribeHostMessages(listener: (msg: HostMessage) => void): () => void {
  const webview = window.chrome?.webview;
  if (!webview) return () => {};

  const handler = (ev: { data: unknown }) => {
    try {
      const data = typeof ev.data === 'string' ? JSON.parse(ev.data) : ev.data;
      if (data && typeof data === 'object' && 'type' in data) {
        listener(data as HostMessage);
      }
    } catch {
      // Ignore malformed IPC frames
    }
  };
  webview.addEventListener('message', handler);
  return () => webview.removeEventListener('message', handler);
}
