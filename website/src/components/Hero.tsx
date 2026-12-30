import { useState } from 'react';
import { ArrowRight, Download, Monitor, Moon, ShieldCheck, Sun } from 'lucide-react';
import { LINKS, RELEASE_META, assetUrl } from '../data/tymeContent';

interface HeroProps {
  siteThemeIsDark: boolean;
}

export function Hero({ siteThemeIsDark }: HeroProps) {
  const [previewOverride, setPreviewOverride] = useState<'dark' | 'light' | null>(null);
  const showDarkShot = previewOverride ? previewOverride === 'dark' : siteThemeIsDark;

  const previewSrc = assetUrl(
    showDarkShot ? '/screenshots/overview-dark.png' : '/screenshots/overview-light.png'
  );

  const previewAlt = showDarkShot
    ? 'TYME Overview dashboard on Windows 11 in Obsidian Dark theme showing daily active time, live current app, focus progress, hourly usage chart, and top applications'
    : 'TYME Overview dashboard on Windows 11 in Warm Stone Light theme showing screen time metrics, focus status, hourly trend chart, and application list';

  return (
    <section
      id="top"
      className="relative scroll-mt-16 overflow-hidden pb-16 pt-12 sm:pb-24 sm:pt-16 lg:pt-20"
    >
      <div className="mx-auto max-w-6xl px-4 sm:px-6 lg:px-8">
        <div className="mx-auto max-w-3xl text-center">
          <a
            href="#download"
            className="inline-flex items-center gap-2 rounded-full border px-3.5 py-1 text-xs font-medium transition-colors hover:opacity-90"
            style={{
              borderColor: 'var(--accent-border)',
              backgroundColor: 'var(--accent-soft)',
              color: 'var(--accent)',
            }}
          >
            <span
              className="h-1.5 w-1.5 rounded-full"
              style={{ backgroundColor: 'var(--accent)' }}
              aria-hidden="true"
            />
            <span>{RELEASE_META.statusLabel} · Open Source (MIT)</span>
            <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
          </a>

          <h1
            className="mt-6 text-4xl font-bold tracking-tight sm:text-5xl lg:text-6xl"
            style={{ color: 'var(--text-main)' }}
          >
            Your time matters.{' '}
            <span style={{ color: 'var(--accent)' }}>Make every minute count.</span>
          </h1>

          <p
            className="mx-auto mt-5 max-w-2xl text-base leading-relaxed sm:text-lg"
            style={{ color: 'var(--text-secondary)' }}
          >
            TYME is a native Windows digital wellbeing application built to help you understand your
            screen time, protect focused work, set healthy limits, and keep every record privately
            on your own machine.
          </p>

          <div className="mt-8 flex flex-wrap items-center justify-center gap-3">
            <a
              href="#download"
              className="inline-flex items-center gap-2 rounded-xl px-6 py-3.5 text-sm font-semibold shadow-sm transition-transform duration-150 hover:-translate-y-0.5 sm:text-base"
              style={{
                backgroundColor: 'var(--accent)',
                color: 'var(--accent-ink)',
              }}
            >
              <Download className="h-4 w-4" aria-hidden="true" />
              <span>Download for Windows</span>
            </a>

            <a
              href={LINKS.githubRepo}
              target="_blank"
              rel="noopener noreferrer"
              className="inline-flex items-center gap-2 rounded-xl border px-6 py-3.5 text-sm font-semibold transition-colors hover:opacity-90 sm:text-base"
              style={{
                borderColor: 'var(--border-strong)',
                backgroundColor: 'var(--bg-card)',
                color: 'var(--text-main)',
              }}
            >
              <span>Explore on GitHub</span>
              <ArrowRight className="h-4 w-4" aria-hidden="true" />
            </a>
          </div>

          <div
            className="mt-7 flex flex-wrap items-center justify-center gap-x-6 gap-y-2 text-xs font-medium sm:text-sm"
            style={{ color: 'var(--text-secondary)' }}
          >
            <span className="inline-flex items-center gap-1.5">
              <Monitor className="h-3.5 w-3.5" style={{ color: 'var(--accent)' }} aria-hidden="true" />
              Windows 10 &amp; 11 (x64)
            </span>
            <span aria-hidden="true">·</span>
            <span>Native C# / .NET 10 / WPF</span>
            <span aria-hidden="true">·</span>
            <span className="inline-flex items-center gap-1.5">
              <ShieldCheck
                className="h-3.5 w-3.5"
                style={{ color: 'var(--accent)' }}
                aria-hidden="true"
              />
              Local-First SQLite · No Account Needed
            </span>
          </div>
        </div>

        {/* Real Desktop Screenshot Showcase Frame */}
        <div className="mt-12 sm:mt-16">
          <div
            className="overflow-hidden rounded-2xl border shadow-2xl"
            style={{
              borderColor: 'var(--border-strong)',
              backgroundColor: 'var(--bg-card)',
            }}
          >
            <div
              className="flex flex-wrap items-center justify-between gap-3 border-b px-4 py-2.5 sm:px-5"
              style={{
                borderColor: 'var(--border-subtle)',
                backgroundColor: 'var(--bg-secondary)',
              }}
            >
              <div className="flex items-center gap-2.5">
                <img
                  src={assetUrl('/tyme-mark.png')}
                  alt=""
                  width={20}
                  height={20}
                  className="h-5 w-5 rounded object-cover"
                />
                <span className="text-xs font-semibold" style={{ color: 'var(--text-main)' }}>
                  TYME — Overview Dashboard
                </span>
                <span
                  className="hidden rounded-md border px-2 py-0.5 font-mono text-[11px] sm:inline-block"
                  style={{
                    borderColor: 'var(--border-subtle)',
                    color: 'var(--text-secondary)',
                    backgroundColor: 'var(--bg-card)',
                  }}
                >
                  Actual Windows Desktop Screenshot
                </span>
              </div>

              <div
                className="inline-flex items-center rounded-lg border p-0.5"
                style={{
                  borderColor: 'var(--border-subtle)',
                  backgroundColor: 'var(--bg-card)',
                }}
                role="group"
                aria-label="Preview screenshot theme"
              >
                <button
                  type="button"
                  onClick={() => setPreviewOverride('dark')}
                  className="inline-flex items-center gap-1.5 rounded-md px-2.5 py-1 text-xs font-medium transition-colors"
                  style={{
                    backgroundColor: showDarkShot ? 'var(--accent)' : 'transparent',
                    color: showDarkShot ? 'var(--accent-ink)' : 'var(--text-secondary)',
                  }}
                  aria-pressed={showDarkShot}
                >
                  <Moon className="h-3 w-3" aria-hidden="true" />
                  <span>Obsidian Dark</span>
                </button>
                <button
                  type="button"
                  onClick={() => setPreviewOverride('light')}
                  className="inline-flex items-center gap-1.5 rounded-md px-2.5 py-1 text-xs font-medium transition-colors"
                  style={{
                    backgroundColor: !showDarkShot ? 'var(--accent)' : 'transparent',
                    color: !showDarkShot ? 'var(--accent-ink)' : 'var(--text-secondary)',
                  }}
                  aria-pressed={!showDarkShot}
                >
                  <Sun className="h-3 w-3" aria-hidden="true" />
                  <span>Warm Stone Light</span>
                </button>
              </div>
            </div>

            <div className="bg-black/20">
              <img
                src={previewSrc}
                alt={previewAlt}
                width={1550}
                height={1025}
                fetchPriority="high"
                decoding="async"
                className="block h-auto w-full object-cover"
              />
            </div>
          </div>
          <p className="mt-3 text-center text-xs" style={{ color: 'var(--text-muted)' }}>
            Captured directly from TYME v0.1.0 running natively on Windows. Switch between Obsidian
            Dark and Warm Stone Light themes inside the app anytime.
          </p>
        </div>
      </div>
    </section>
  );
}
