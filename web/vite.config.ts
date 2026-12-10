import { defineConfig } from 'vite';
import { VitePWA } from 'vite-plugin-pwa';

// BASE_PATH serve per GitHub Pages (es. "/tartufi/"); in locale resta "/".
const base = process.env.BASE_PATH ?? '/';

export default defineConfig({
  base,
  server: { host: true },
  build: { chunkSizeWarningLimit: 1500 },
  plugins: [
    VitePWA({
      registerType: 'autoUpdate',
      includeAssets: ['favicon.svg', 'icon-192.png'],
      manifest: {
        name: 'TartufoMap – dove cercare i tartufi',
        short_name: 'TartufoMap',
        description: 'Probabilità di tartufi per comune, specie e mese in Toscana, Umbria e Marche.',
        lang: 'it',
        theme_color: '#1f3d2b',
        background_color: '#faf6ee',
        display: 'standalone',
        start_url: base,
        scope: base,
        icons: [
          { src: 'icon-192.png', sizes: '192x192', type: 'image/png' },
          { src: 'icon-512.png', sizes: '512x512', type: 'image/png' },
          { src: 'icon-512.png', sizes: '512x512', type: 'image/png', purpose: 'maskable' },
        ],
      },
      workbox: {
        globPatterns: ['**/*.{js,mjs,css,html,svg,png}'],
        maximumFileSizeToCacheInBytes: 5 * 1024 * 1024,
        runtimeCaching: [
          {
            // Dati: prima la rete (aggiornati ogni notte), poi la cache se sei nel bosco senza campo.
            urlPattern: ({ url }) => url.pathname.includes('/data/'),
            handler: 'NetworkFirst',
            options: {
              cacheName: 'tartufomap-data',
              networkTimeoutSeconds: 4,
              expiration: { maxEntries: 800, maxAgeSeconds: 60 * 60 * 24 * 30 },
            },
          },
          {
            urlPattern: ({ url }) => url.hostname.endsWith('opentopomap.org') || url.hostname === 'tile.openstreetmap.org' || url.hostname === 'server.arcgisonline.com' || url.pathname.startsWith('/elevation-tiles-prod/'),
            handler: 'CacheFirst',
            options: {
              cacheName: 'tartufomap-tiles',
              expiration: { maxEntries: 3000, maxAgeSeconds: 60 * 60 * 24 * 30 },
              cacheableResponse: { statuses: [0, 200] },
            },
          },
        ],
      },
    }),
  ],
});
