import { defineConfig } from 'vitest/config';
import preact from '@preact/preset-vite';

// The build goes straight into the server's wwwroot, with fixed file names: the server serves
// /, /app.js, /app.css and the fonts, from files embedded in the exe, so there is no hashing.
export default defineConfig({
  plugins: [preact()],
  build: {
    outDir: '../Capataz.Server/wwwroot',
    emptyOutDir: true,
    cssCodeSplit: false,
    sourcemap: false,
    rollupOptions: {
      input: 'index.html',
      output: {
        entryFileNames: 'app.js',
        chunkFileNames: 'app-[name].js',
        assetFileNames: (info) => (info.names?.some((n) => n.endsWith('.css')) ? 'app.css' : '[name][extname]'),
      },
    },
  },
  // Pure-logic tests only (node, no DOM). The production build starts at index.html, so tests never reach the bundle.
  test: {
    environment: 'node',
    include: ['src/**/*.test.ts'],
    setupFiles: ['src/test/setup.ts'],
  },
  server: {
    port: 5173,
    proxy: {
      '/api/': 'http://127.0.0.1:5317',
      '/jobs': 'http://127.0.0.1:5317',
      '/artifacts': 'http://127.0.0.1:5317',
      '/ui': 'http://127.0.0.1:5317',
      '/health': 'http://127.0.0.1:5317',
      '/budget': 'http://127.0.0.1:5317',
      '/claude': 'http://127.0.0.1:5317',
      '/codex': 'http://127.0.0.1:5317',
      '/antigravity': 'http://127.0.0.1:5317',
      '/usage': 'http://127.0.0.1:5317',
      '/stats': 'http://127.0.0.1:5317',
      '/config': 'http://127.0.0.1:5317',
      '/remote': 'http://127.0.0.1:5317',
      '/workers': 'http://127.0.0.1:5317',
      '/workspaces': 'http://127.0.0.1:5317',
      '/threads': 'http://127.0.0.1:5317',
    },
  },
});
