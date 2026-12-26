import React from 'react';
import { postToHost } from '../bridge';

interface ErrorBoundaryProps {
  name: string;
  children: React.ReactNode;
}

interface ErrorBoundaryState {
  hasError: boolean;
  message: string;
}

export class ErrorBoundary extends React.Component<ErrorBoundaryProps, ErrorBoundaryState> {
  constructor(props: ErrorBoundaryProps) {
    super(props);
    this.state = { hasError: false, message: '' };
  }

  static getDerivedStateFromError(error: Error): ErrorBoundaryState {
    return { hasError: true, message: error?.message || '界面渲染异常' };
  }

  componentDidCatch(error: Error, info: React.ErrorInfo): void {
    postToHost('log-error', {
      message: `[ErrorBoundary:${this.props.name}] ${error?.stack || error?.message}\n${info.componentStack || ''}`,
    });
  }

  private handleRecover = () => {
    this.setState({ hasError: false, message: '' });
  };

  render() {
    if (this.state.hasError) {
      return (
        <div className="error-boundary-box">
          <div className="error-boundary-title">组件渲染已恢复保护 ({this.props.name})</div>
          <div className="error-boundary-msg">{this.state.message}</div>
          <button className="primary-btn" onClick={this.handleRecover}>
            重新加载组件
          </button>
        </div>
      );
    }
    return this.props.children;
  }
}
