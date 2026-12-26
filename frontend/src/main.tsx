import React from 'react';
import ReactDOM from 'react-dom/client';
import App from './App';
import SettingsWindowApp from './SettingsWindowApp';
import './styles.css';

const params = new URLSearchParams(window.location.search);
const isSettingsView = params.get('view') === 'settings';

ReactDOM.createRoot(document.getElementById('root')!).render(
  <React.StrictMode>
    {isSettingsView ? <SettingsWindowApp /> : <App />}
  </React.StrictMode>
);
