import React from 'react';
import { FolderOpen, X } from 'lucide-react';
import { postToHost } from '../bridge';
import type { CrashReportInfo } from '../types';

interface CrashReportModalProps {
  report: CrashReportInfo | null;
  onDismiss: () => void;
}

/**
 * v1.5 Requirement #6: Post-crash notification modal displayed on next launch when a
 * sanitized backend crash report was recorded in %APPDATA%\AppleMusicLyrics\logs\.
 */
export const CrashReportModal: React.FC<CrashReportModalProps> = ({ report, onDismiss }) => {
  if (!report) return null;

  const handleOpenFolder = () => {
    postToHost('open-logs-folder', { fileName: report.fileName });
  };

  const handleClose = () => {
    postToHost('dismiss-crash-report');
    onDismiss();
  };

  return (
    <div
      className="confirm-overlay crash-modal-overlay"
      onMouseDown={(e) => e.target === e.currentTarget && handleClose()}
    >
      <div className="confirm-card settings-dialog-card crash-modal-card">
        <div className="crash-modal-head">
          <div className="confirm-title">检测到上次运行异常</div>
          <button
            type="button"
            className="crash-modal-close"
            aria-label="关闭"
            onClick={handleClose}
          >
            <X size={14} />
          </button>
        </div>

        <p className="confirm-text crash-prompt-text">
          啊哈，似了，请找到作者把以下文件发给他，他会想办法的（）
        </p>

        <div className="crash-file-pill" title={report.fullPath || report.fileName}>
          {report.fileName}
        </div>

        <div className="confirm-actions">
          <button type="button" className="mini-action" onClick={handleClose}>
            知道了
          </button>
          <button type="button" className="mini-action primary" onClick={handleOpenFolder}>
            <FolderOpen size={13} /> 打开日志文件夹
          </button>
        </div>
      </div>
    </div>
  );
};
