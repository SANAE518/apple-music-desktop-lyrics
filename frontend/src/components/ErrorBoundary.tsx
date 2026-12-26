import React from 'react';
import { FolderOpen, RotateCcw } from 'lucide-react';
import { postToHost, subscribeHostMessages } from '../bridge';

interface ErrorBoundaryProps {
  name: string;
  children: React.ReactNode;
}

interface ErrorBoundaryState {
  hasError: boolean;
  message: string;
  crashFileName: string | null;
}

/**
 * v1.5 Requirement #6: Sanitized crash reporting & custom recovery fallback UI.
 * Displays the exact author-requested crash prompt with the generated log filename
 * and a one-click button to reveal & select that file in Windows Explorer.
 */
export class ErrorBoundary extends React.Component<ErrorBoundaryProps, ErrorBoundaryState> {
  private unsubHost?: () => void;

  constructor(props: ErrorBoundaryProps) {
    super(props);
    this.state = { hasError: false, message: '', crashFileName: null };
  }

  static getDerivedStateFromError(error: Error): Partial<ErrorBoundaryState> {
    return { hasError: true, message: error?.message || '界面渲染异常' };
  }

  componentDidMount(): void {
    this.unsubHost = subscribeHostMessages((msg) => {
      if (msg.type === 'crash-report-saved' && msg.payload?.fileName && this.state.hasError) {
        this.setState({ crashFileName: msg.payload.fileName });
      }
    });
  }

  componentWillUnmount(): void {
    this.unsubHost?.();
  }

  componentDidCatch(error: Error, info: React.ErrorInfo): void {
    postToHost('report-frontend-crash', {
      source: `ErrorBoundary:${this.props.name}`,
      message: `${error?.stack || error?.message}\n${info.componentStack || ''}`,
    });
  }

  private handleRecover = () => {
    this.setState({ hasError: false, message: '', crashFileName: null });
  };

  private handleOpenLogs = () => {
    postToHost('open-logs-folder', { fileName: this.state.crashFileName || undefined });
  };

  render() {
    if (this.state.hasError) {
      return (
        <div className="error-boundary-box">
          <div className="error-boundary-title">
            啊哈，似了，请找到作者把以下文件发给他，他会想办法的（）
          </div>
          <div className="crash-file-pill">
            {this.state.crashFileName || '正在生成脱敏崩溃日志…'}
          </div>
          {this.state.message && (
            <div className="error-boundary-msg">{this.state.message}</div>
          )}
          <div className="error-boundary-actions">
            <button type="button" className="mini-action primary" onClick={this.handleOpenLogs}>
              <FolderOpen size={13} /> 打开日志文件夹
            </button>
            <button type="button" className="mini-action" onClick={this.handleRecover}>
              <RotateCcw size={13} /> 重新加载
            </button>
          </div>
        </div>
      );
    }
    return this.props.children;
  }
}
