import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

const api = process.env.PRUDENCE_API_URL ?? 'http://localhost:5080'

export default defineConfig({
  plugins: [react()],
  server: {
    port: 5173,
    strictPort: true,
    // Same-origin in development: the refresh cookie (SameSite=Strict, Path=/api/auth) just works.
    proxy: {
      '/api': { target: api, changeOrigin: false },
      '/hubs': { target: api, ws: true, changeOrigin: false },
      '/health': { target: api },
    },
  },
  build: {
    // The API serves the built SPA, so production is a single deployable unit.
    outDir: '../backend/src/Prudence.Api/wwwroot',
    emptyOutDir: true,
    // three.js is isolated in a lazily loaded chunk (~240 kB gzip) used only by the desktop landing hero.
    chunkSizeWarningLimit: 1000,
  },
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test-setup.ts'],
    include: ['src/**/*.test.{ts,tsx}'],
  },
} as never)
