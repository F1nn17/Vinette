/// <reference types="vitest/config" />
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath, URL } from 'node:url';
import tailwindcss from '@tailwindcss/vite';
import react from '@vitejs/plugin-react';
import { visualizer } from 'rollup-plugin-visualizer';
import { defineConfig, type Plugin } from 'vite';

/**
 * Gives the service worker (public/sw.js) the identity of the build: a hash of the names of the built files, which carry the hash
 * of their content. A new build is then a new worker, which the browser notices and the page offers as an update.
 */
function serviceWorkerVersion(): Plugin {
  let outDir = 'dist';
  let buildId = '';
  return {
    name: 'vinette-service-worker-version',
    apply: 'build',
    configResolved: (config) => void (outDir = config.build.outDir),
    generateBundle(_options, bundle) {
      buildId = createHash('sha256')
        .update(Object.keys(bundle).sort().join('\n'))
        .digest('hex')
        .slice(0, 16);
    },
    writeBundle() {
      const file = join(outDir, 'sw.js');
      writeFileSync(file, readFileSync(file, 'utf8').replace('__BUILD_ID__', buildId));
    },
  };
}

const backend = process.env.VINETTE_BACKEND_URL ?? 'http://localhost:5080';

export default defineConfig({
  plugins: [
    react(),
    tailwindcss(),
    serviceWorkerVersion(),
    // ANALYZE=1 pnpm build: what is in each file, as JSON (dist/stats.json) for scripts/bundle-composition.mjs.
    ...(process.env.ANALYZE
      ? [visualizer({ template: 'raw-data', filename: 'dist/stats.json', gzipSize: true })]
      : []),
  ],
  resolve: {
    alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) },
  },
  server: {
    port: 5173,
    proxy: {
      '/api': { target: backend, changeOrigin: true },
      '/hubs': { target: backend, changeOrigin: true, ws: true },
      '/branding': { target: backend, changeOrigin: true },
      '/manifest.webmanifest': { target: backend, changeOrigin: true },
    },
  },
  build: {
    outDir: 'dist',
    sourcemap: false,
  },
  test: {
    environment: 'jsdom',
    globals: true,
    setupFiles: ['./src/test-setup.ts'],
    include: ['src/**/*.test.{ts,tsx}'],
    // Vitest replaces CSS with nothing; the contrast test reads the design tokens from their file (tokens-contrast.test.ts).
    css: { include: [/styles\/tokens\.css/] },
    // Only with `pnpm test:coverage` (CI): the numbers go to scripts/coverage-ratchet.mjs, which fails when they fall below the floor (VIN-280).
    coverage: {
      provider: 'v8',
      include: ['src/**/*.{ts,tsx}'],
      exclude: [
        'src/**/*.test.{ts,tsx}',
        'src/test-setup.ts',
        'src/shared/api/schema.d.ts',
        'src/**/*.d.ts',
      ],
      reporter: ['json-summary', 'lcov', 'text-summary'],
    },
  },
});
