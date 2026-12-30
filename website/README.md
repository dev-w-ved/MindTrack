# TYME Official Website

Static product website for **TYME** (internal repository: [`dev-w-ved/MindTrack`](https://github.com/dev-w-ved/MindTrack)), a native Windows 10 & Windows 11 digital wellbeing application built with C#, .NET 10, WPF, and SQLite.

## Stack

- **React 19** + **TypeScript 5.7**
- **Vite 6** static bundler
- **Tailwind CSS v4** (`@tailwindcss/vite`)
- **Self-hosted `@fontsource` fonts** (`Inter`, `Plus Jakarta Sans`, `JetBrains Mono` — zero external Google Fonts CDN calls)
- **Lucide React** icons

## Project Structure

```text
website/
├── public/
│   ├── favicon.ico
│   ├── robots.txt
│   ├── tyme-icon.png
│   ├── tyme-mark.png
│   ├── tyme-logo-dark.png
│   ├── tyme-logo-light.png
│   └── screenshots/
│       ├── overview-dark.png
│       ├── overview-light.png
│       ├── screentime-dark.png
│       ├── focus-dark.png
│       ├── websites-dark.png
│       └── insights-light.png
├── src/
│   ├── components/
│   │   ├── Navbar.tsx
│   │   ├── Hero.tsx
│   │   ├── Features.tsx
│   │   ├── ProductShowcase.tsx
│   │   ├── HowItWorks.tsx
│   │   ├── DownloadSection.tsx
│   │   ├── PrivacySecurity.tsx
│   │   ├── FaqSection.tsx
│   │   └── AboutFooter.tsx
│   ├── data/
│   │   └── tymeContent.ts
│   ├── App.tsx
│   ├── index.css
│   ├── main.tsx
│   └── vite-env.d.ts
├── .gitignore
├── index.html
├── package.json
├── package-lock.json
├── tsconfig.json
└── vite.config.ts
```

## Local Development

```powershell
cd website
npm ci
npm run dev
```

Vite serves the site at `http://localhost:5173`.

## Production Build & Preview

```powershell
cd website
npm run build
npm run preview
```

`npm run build` runs strict TypeScript typechecking (`tsc --noEmit`) followed by `vite build`, outputting static assets to `website/dist/` without emitting `tsconfig.tsbuildinfo`.

## Updating Release Links

All GitHub repository URLs, release version tags, Portable ZIP download URLs, SHA-256 checksum URLs, and copy live in [`src/data/tymeContent.ts`](src/data/tymeContent.ts). Updating `RELEASE_VERSION` and filenames at the top of `tymeContent.ts` updates the entire website cleanly.

## Deployment

`website/dist/` is a self-contained static bundle. Zero server-side runtime, database, or environment secrets are required.

- **Vercel**: Import `dev-w-ved/MindTrack`, set **Root Directory** to `website`, Framework Preset `Vite`, Build Command `npm run build`, Output Directory `dist`.
- **Cloudflare Pages**: Set Root directory to `website`, build command `npm run build`, build output directory `dist`.
- **Netlify**: Set Base directory to `website`, build command `npm run build`, publish directory `website/dist`.
- **GitHub Pages (Project Subpath, e.g. `https://<user>.github.io/MindTrack/`)**:
  Set `VITE_BASE_PATH` to your repository subpath during build so assets resolve under `/MindTrack/`:
  ```powershell
  $env:VITE_BASE_PATH="/MindTrack/"
  npm run build
  ```
  (On Linux/GitHub Actions: `VITE_BASE_PATH=/MindTrack/ npm run build` and upload `website/dist` via `actions/upload-pages-artifact`.)

## Domain & Canonical SEO Checklist

Until a live production origin is configured, `vite.config.ts` intentionally omits `<link rel="canonical">`, `og:url`, and `sitemap.xml` so no invalid relative `<loc>` or placeholder domain is published.

Once your production domain is ready, pass `VITE_SITE_URL` during build:

```powershell
$env:VITE_SITE_URL="https://<your-real-domain>"
# Optional for GitHub Pages subpath: $env:VITE_BASE_PATH="/MindTrack/"
npm run build
```

When `VITE_SITE_URL` is set, the `tyme-domain-seo` Vite plugin in [`vite.config.ts`](vite.config.ts) automatically:

1. Injects `<link rel="canonical" href="https://<your-real-domain>/" />` and `<meta property="og:url" ... />` in `dist/index.html`.
2. Upgrades `og:image` and `twitter:image` to absolute HTTPS image URLs.
3. Emits `dist/sitemap.xml` with the absolute `<loc>`.
4. Writes `Sitemap: https://<your-real-domain>/sitemap.xml` to `dist/robots.txt`.

## Creating a Clean Source Archive

Source archives should exclude `node_modules/`, `dist/`, `.vite/`, and `*.tsbuildinfo` while retaining `package.json`, `package-lock.json`, `public/`, `src/`, `index.html`, `tsconfig.json`, and `vite.config.ts`. After extracting a source archive, run:

```powershell
npm ci
npm run build
```
