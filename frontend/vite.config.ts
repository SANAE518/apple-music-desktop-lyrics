import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import path from 'node:path';

const pixiStub = path.resolve(__dirname, 'src/polyfills/pixi-noop.ts');

export default defineConfig({
  plugins: [react()],
  base: './',
  resolve: {
    alias: {
      path: path.resolve(__dirname, 'src/polyfills/path.ts'),
      '@pixi/app': pixiStub,
      '@pixi/core': pixiStub,
      '@pixi/display': pixiStub,
      '@pixi/filter-blur': pixiStub,
      '@pixi/filter-bulge-pinch': pixiStub,
      '@pixi/filter-color-matrix': pixiStub,
      '@pixi/sprite': pixiStub,
    },
  },
  build: {
    outDir: '../host/wwwroot',
    emptyOutDir: true,
    sourcemap: false,
  },
  server: {
    port: 5173,
    strictPort: true,
  },
});
