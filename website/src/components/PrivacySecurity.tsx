import { Check, Database, ExternalLink, FileText, GlobeLock, KeyRound, Lock } from 'lucide-react';
import { LINKS, PRIVACY_CONTROLS, WEBSITE_PRIVACY_POINTS } from '../data/tymeContent';

const PRIVACY_ICONS = [Database, KeyRound, Lock, FileText] as const;

export function PrivacySecurity() {
  return (
    <section
      id="privacy"
      className="reveal-section scroll-mt-16 border-t py-20 sm:py-24"
      style={{
        borderColor: 'var(--border-subtle)',
        backgroundColor: 'var(--bg-secondary)',
      }}
    >
      <div className="mx-auto max-w-6xl px-4 sm:px-6 lg:px-8">
        <div className="grid gap-10 lg:grid-cols-12 lg:items-start">
          <div className="lg:col-span-5">
            <p
              className="font-mono text-xs font-semibold uppercase tracking-[0.14em]"
              style={{ color: 'var(--accent)' }}
            >
              Privacy &amp; Architecture
            </p>
            <h2
              className="mt-2 text-3xl font-bold tracking-tight sm:text-4xl"
              style={{ color: 'var(--text-main)' }}
            >
              Your digital life should remain yours.
            </h2>
            <p className="mt-4 text-base leading-relaxed" style={{ color: 'var(--text-secondary)' }}>
              TYME is built on a straightforward rule: screen-time metrics belong on your computer,
              never on remote analytics servers. Every privacy trade-off and local safeguard is
              documented openly in{' '}
              <code className="text-xs">PRIVACY.md</code>.
            </p>

            <div className="mt-6 flex flex-wrap gap-2">
              {[
                'Zero cloud accounts',
                'No telemetry or crash uploads',
                'No screenshots or keylogging',
                'Full history export & wipe',
              ].map((pill) => (
                <span
                  key={pill}
                  className="rounded-full border px-3 py-1 text-xs font-medium"
                  style={{
                    borderColor: 'var(--border-subtle)',
                    backgroundColor: 'var(--bg-card)',
                    color: 'var(--text-main)',
                  }}
                >
                  {pill}
                </span>
              ))}
            </div>

            <div
              className="mt-6 rounded-2xl border p-4"
              style={{
                borderColor: 'var(--border-subtle)',
                backgroundColor: 'var(--bg-card)',
              }}
            >
              <div className="flex items-center gap-2">
                <GlobeLock className="h-4 w-4" style={{ color: 'var(--accent)' }} aria-hidden="true" />
                <h3 className="text-sm font-semibold" style={{ color: 'var(--text-main)' }}>
                  Website Privacy (Separate from the Windows App)
                </h3>
              </div>
              <ul className="mt-3 space-y-2 text-xs leading-relaxed" style={{ color: 'var(--text-secondary)' }}>
                {WEBSITE_PRIVACY_POINTS.map((point) => (
                  <li key={point} className="flex items-start gap-2">
                    <Check
                      className="mt-0.5 h-3.5 w-3.5 shrink-0"
                      style={{ color: 'var(--accent)' }}
                      aria-hidden="true"
                    />
                    <span>{point}</span>
                  </li>
                ))}
              </ul>
            </div>

            <div className="mt-6 flex flex-wrap gap-4 text-sm font-semibold">
              <a
                href={LINKS.privacyPolicy}
                target="_blank"
                rel="noopener noreferrer"
                className="inline-flex items-center gap-1.5 underline-offset-4 hover:underline"
                style={{ color: 'var(--accent)' }}
              >
                <span>Read full PRIVACY.md on GitHub</span>
                <ExternalLink className="h-4 w-4" aria-hidden="true" />
              </a>
            </div>
          </div>

          <div className="grid grid-cols-1 gap-4 sm:grid-cols-2 lg:col-span-7">
            {PRIVACY_CONTROLS.map((control, index) => {
              const Icon = PRIVACY_ICONS[index % PRIVACY_ICONS.length];
              return (
                <article
                  key={control.title}
                  className="rounded-2xl border p-5"
                  style={{
                    borderColor: 'var(--border-subtle)',
                    backgroundColor: 'var(--bg-card)',
                  }}
                >
                  <div
                    className="inline-flex h-9 w-9 items-center justify-center rounded-lg border"
                    style={{
                      borderColor: 'var(--accent-border)',
                      backgroundColor: 'var(--accent-soft)',
                      color: 'var(--accent)',
                    }}
                  >
                    <Icon className="h-4 w-4" aria-hidden="true" />
                  </div>
                  <h3 className="mt-4 text-base font-semibold" style={{ color: 'var(--text-main)' }}>
                    {control.title}
                  </h3>
                  <p
                    className="mt-2 text-sm leading-relaxed"
                    style={{ color: 'var(--text-secondary)' }}
                  >
                    {control.detail}
                  </p>
                </article>
              );
            })}
          </div>
        </div>
      </div>
    </section>
  );
}
