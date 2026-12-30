import { defineConfig, type Plugin } from 'vite';
import react from '@vitejs/plugin-react';
import tailwindcss from '@tailwindcss/vite';

function normalizeBase(rawBase: string | undefined): string {
  const value = rawBase?.trim() || '/';
  const withLeading = value.startsWith('/') ? value : `/${value}`;
  return withLeading.endsWith('/') ? withLeading : `${withLeading}/`;
}

function parseConfiguredSiteOrigin(rawSiteUrl: string | undefined): string | null {
  if (!rawSiteUrl || !rawSiteUrl.trim()) return null;
  const parsed = new URL(rawSiteUrl.trim());
  if (parsed.protocol !== 'https:' && parsed.protocol !== 'http:') {
    throw new Error(`VITE_SITE_URL must use http or https protocol, got: ${rawSiteUrl}`);
  }
  return parsed.origin;
}

/**
 * Generates domain-dependent SEO artifacts (canonical link, og:url, absolute image URLs,
 * sitemap.xml, and robots.txt Sitemap directive) ONLY when VITE_SITE_URL is explicitly configured.
 * Without VITE_SITE_URL, relative social assets remain valid and no fake domain or invalid
 * relative sitemap is emitted.
 */
function domainSeoPlugin(basePath: string, siteOrigin: string | null): Plugin {
  const canonicalUrl = siteOrigin ? `${siteOrigin}${basePath}` : null;

  return {
    name: 'tyme-domain-seo',
    transformIndexHtml(html) {
      if (!canonicalUrl || !siteOrigin) {
        return html.replace(/^\s*<!-- CANONICAL_AND_OG_URL_PLACEHOLDER -->\r?\n?/m, '');
      }

      let updated = html.replace(
        '<!-- CANONICAL_AND_OG_URL_PLACEHOLDER -->',
        `<link rel="canonical" href="${canonicalUrl}" />\n    <meta property="og:url" content="${canonicalUrl}" />`
      );

      updated = updated.replaceAll(
        `${basePath}tyme-logo-dark.png`,
        `${siteOrigin}${basePath}tyme-logo-dark.png`
      );
      return updated;
    },
    generateBundle() {
      if (!canonicalUrl) return;

      this.emitFile({
        type: 'asset',
        fileName: 'sitemap.xml',
        source: [
          '<?xml version="1.0" encoding="UTF-8"?>',
          '<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">',
          '  <url>',
          `    <loc>${canonicalUrl}</loc>`,
          '    <changefreq>monthly</changefreq>',
          '    <priority>1.0</priority>',
          '  </url>',
          '</urlset>',
          '',
        ].join('\n'),
      });

      this.emitFile({
        type: 'asset',
        fileName: 'robots.txt',
        source: ['User-agent: *', 'Allow: /', '', `Sitemap: ${canonicalUrl}sitemap.xml`, ''].join(
          '\n'
        ),
      });
    },
  };
}

// Default '/' works for Vercel, Cloudflare Pages, Netlify, and local preview.
// For GitHub Pages project sites (e.g. https://<user>.github.io/MindTrack/),
// build with VITE_BASE_PATH=/MindTrack/.
// Once a production domain is assigned, also pass VITE_SITE_URL=https://<your-domain>.
const basePath = normalizeBase(process.env.VITE_BASE_PATH);
const siteOrigin = parseConfiguredSiteOrigin(process.env.VITE_SITE_URL);

export default defineConfig({
  base: basePath,
  plugins: [react(), tailwindcss(), domainSeoPlugin(basePath, siteOrigin)],
});
