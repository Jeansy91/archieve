import path from 'node:path'
import { cpSync, existsSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { defineConfig } from 'astro/config'
import starlight from '@astrojs/starlight'
import { satteri } from '@astrojs/markdown-satteri'
import { externalizeScripts } from './src/plugins/externalize-scripts.mjs'
import { docsLinks } from './src/plugins/docs-links.mjs'
import { base, docsDir, repoUrl, site } from './src/site.mjs'

// Serves docs/screenshots at <base>/screenshots/ (dev) and copies them into dist (build).
const screenshotsDir = path.join(docsDir, 'screenshots')
const screenshots = {
  name: 'archieve-screenshots',
  hooks: {
    'astro:server:setup': ({ server }) => {
      const prefix = (base === '/' ? '' : base) + '/screenshots/'
      server.middlewares.use((req, res, next) => {
        const url = (req.url || '').split('?')[0]
        if (!url.startsWith(prefix)) return next()
        const f = path.join(screenshotsDir, path.basename(decodeURI(url)))
        if (!f.endsWith('.webp') || !existsSync(f)) return next()
        res.setHeader('Content-Type', 'image/webp')
        res.end(readFileSync(f))
      })
    },
    'astro:build:done': ({ dir }) => {
      cpSync(screenshotsDir, path.join(fileURLToPath(dir), 'screenshots'), { recursive: true })
    },
  },
}

// Sidebar order of the guides. The wiki build reads these lists too (scripts/wiki-sync/build.mjs).
const admin = [
  'installation',
  'games-folder',
  'versions',
  'extras',
  'metadata',
  'ai-texts',
  'users',
  'wishes',
  'reverse-proxy',
  'configuration',
  'backup-and-updates',
  'privacy',
  'troubleshooting',
]
const user = ['getting-started', 'library', 'wishes', 'windows-client', 'install-from-web', 'account']
const reference = ['architecture']

const guide = (dir, slugs) => [
  { slug: dir, label: 'Overview', translations: { de: 'Übersicht' } },
  ...slugs.map((s) => ({ slug: `${dir}/${s}` })),
]

export default defineConfig({
  site,
  base,
  trailingSlash: 'always',
  build: { inlineStylesheets: 'never' },
  vite: {
    build: { assetsInlineLimit: 0 },
    // The landing page reads the screenshots from docs/ (or DOCS_DIR).
    resolve: { alias: { '@screenshots': screenshotsDir } },
    server: { fs: { allow: ['..', docsDir] } },
  },
  markdown: { processor: satteri({ mdastPlugins: [docsLinks()] }) },
  integrations: [
    screenshots,
    externalizeScripts(),
    starlight({
      title: 'Archieve',
      description: 'A self-hosted game library that runs on your own server.',
      favicon: '/favicon.svg',
      social: [{ icon: 'github', label: 'GitHub', href: repoUrl }],
      pagination: false,
      defaultLocale: 'root',
      locales: {
        root: { label: 'English', lang: 'en' },
        de: { label: 'Deutsch', lang: 'de' },
      },
      customCss: [
        '@fontsource-variable/archivo/wdth.css',
        './src/styles/tokens.css',
        './src/styles/starlight.css',
        './src/styles/landing.css',
      ],
      expressiveCode: {
        styleOverrides: {
          borderRadius: '0',
          borderColor: 'var(--ar-line)',
          frames: { shadowColor: 'transparent' },
        },
      },
      components: {
        FallbackContentNotice: './src/components/FallbackContentNotice.astro',
        Footer: './src/components/Footer.astro',
        Header: './src/components/Header.astro',
        LanguageSelect: './src/components/LanguageSelect.astro',
        MobileMenuFooter: './src/components/MobileMenuFooter.astro',
        PageTitle: './src/components/PageTitle.astro',
        SiteTitle: './src/components/SiteTitle.astro',
        SocialIcons: './src/components/SocialIcons.astro',
        ThemeProvider: './src/components/ThemeProvider.astro',
        ThemeSelect: './src/components/ThemeSelect.astro',
      },
      head: [
        // The browser tab follows the system: the light logo on light systems.
        { tag: 'link', attrs: { rel: 'icon', type: 'image/svg+xml', media: '(prefers-color-scheme: light)', href: base.replace(/\/$/, '') + '/logo-light.svg' } },
        { tag: 'meta', attrs: { property: 'og:image', content: new URL(base.replace(/\/$/, '') + '/og.png', site).href } },
        { tag: 'meta', attrs: { property: 'og:image:width', content: '1280' } },
        { tag: 'meta', attrs: { property: 'og:image:height', content: '640' } },
        { tag: 'meta', attrs: { property: 'og:image:alt', content: 'Archieve. Your games, on your own server.' } },
        { tag: 'meta', attrs: { name: 'twitter:card', content: 'summary_large_image' } },
      ],
      sidebar: [
        { label: 'Admin guide', translations: { de: 'Admin-Handbuch' }, items: guide('admin', admin) },
        { label: 'User guide', translations: { de: 'Benutzerhandbuch' }, items: guide('user', user) },
        { label: 'Reference', translations: { de: 'Referenz' }, items: reference.map((slug) => ({ slug })) },
      ],
    }),
  ],
})
