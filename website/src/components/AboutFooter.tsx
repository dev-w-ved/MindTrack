import { ExternalLink } from 'lucide-react';
import { LINKS, RELEASE_META, assetUrl } from '../data/tymeContent';

const TECH_STACK = [
  'C# & .NET 10',
  'WPF & MVVM',
  'SQLite (WAL)',
  'Win32 Foreground Hooks',
  'Chrome & Edge MV3',
  'Windows Native Messaging',
  'MIT Open Source',
] as const;

export function AboutFooter() {
  return (
    <>
      <section
        id="about"
        className="reveal-section scroll-mt-16 border-t py-16 sm:py-20"
        style={{
          borderColor: 'var(--border-subtle)',
          backgroundColor: 'var(--bg-secondary)',
        }}
      >
        <div className="mx-auto max-w-6xl px-4 sm:px-6 lg:px-8">
          <div
            className="rounded-2xl border p-6 sm:p-10"
            style={{
              borderColor: 'var(--border-subtle)',
              backgroundColor: 'var(--bg-card)',
            }}
          >
            <div className="grid gap-8 lg:grid-cols-12 lg:items-center">
              <div className="lg:col-span-7">
                <p
                  className="font-mono text-xs font-semibold uppercase tracking-[0.14em]"
                  style={{ color: 'var(--accent)' }}
                >
                  About TYME
                </p>
                <h2
                  className="mt-2 text-2xl font-bold tracking-tight sm:text-3xl"
                  style={{ color: 'var(--text-main)' }}
                >
                  Technology should work for you, not against you.
                </h2>
                <p
                  className="mt-3 text-sm leading-relaxed sm:text-base"
                  style={{ color: 'var(--text-secondary)' }}
                >
                  <strong>TYME</strong> was built as a calm, dependable native Windows desktop tool
                  for people who want honest visibility into their daily digital habits without
                  heavy telemetry, subscription walls, or browser-wrapper overhead. Internally, the
                  open-source codebase and Windows data folder retain the legacy{' '}
                  <code className="text-xs">MindTrack</code> technical identifier so existing users
                  upgrade cleanly without migrating data paths.
                </p>
              </div>

              <div className="lg:col-span-5">
                <p
                  className="font-mono text-xs font-semibold uppercase tracking-[0.12em]"
                  style={{ color: 'var(--text-muted)' }}
                >
                  Engineering Foundation
                </p>
                <div className="mt-3 flex flex-wrap gap-2">
                  {TECH_STACK.map((item) => (
                    <span
                      key={item}
                      className="rounded-lg border px-3 py-1.5 font-mono text-xs font-medium"
                      style={{
                        borderColor: 'var(--border-subtle)',
                        backgroundColor: 'var(--bg-secondary)',
                        color: 'var(--text-main)',
                      }}
                    >
                      {item}
                    </span>
                  ))}
                </div>
              </div>
            </div>
          </div>
        </div>
      </section>

      <footer
        className="border-t py-12"
        style={{
          borderColor: 'var(--border-subtle)',
          backgroundColor: 'var(--bg-main)',
        }}
      >
        <div className="mx-auto max-w-6xl px-4 sm:px-6 lg:px-8">
          <div className="grid gap-10 sm:grid-cols-2 lg:grid-cols-12">
            <div className="lg:col-span-5">
              <div className="flex items-center gap-2.5">
                <img
                  src={assetUrl('/tyme-icon.png')}
                  alt=""
                  width={32}
                  height={32}
                  className="h-8 w-8 rounded-lg border object-cover"
                  style={{ borderColor: 'var(--border-strong)' }}
                />
                <span
                  className="font-mono text-base font-bold tracking-[0.12em]"
                  style={{ color: 'var(--text-main)' }}
                >
                  TYME
                </span>
              </div>
              <p className="mt-3 max-w-sm text-sm" style={{ color: 'var(--text-secondary)' }}>
                Understand your time. Take control of your day. Native digital wellbeing for
                Windows 10 and Windows 11.
              </p>
              <p className="mt-4 font-mono text-xs" style={{ color: 'var(--text-muted)' }}>
                {RELEASE_META.statusLabel}
              </p>
            </div>

            <div className="lg:col-span-3">
              <h3
                className="font-mono text-xs font-semibold uppercase tracking-[0.12em]"
                style={{ color: 'var(--text-main)' }}
              >
                Website
              </h3>
              <ul className="mt-3 space-y-2 text-sm" style={{ color: 'var(--text-secondary)' }}>
                <li>
                  <a href="#features" className="hover:underline">
                    Features
                  </a>
                </li>
                <li>
                  <a href="#showcase" className="hover:underline">
                    Screenshots
                  </a>
                </li>
                <li>
                  <a href="#download" className="hover:underline">
                    Download
                  </a>
                </li>
                <li>
                  <a href="#privacy" className="hover:underline">
                    Privacy
                  </a>
                </li>
                <li>
                  <a href="#faq" className="hover:underline">
                    FAQ
                  </a>
                </li>
              </ul>
            </div>

            <div className="lg:col-span-4">
              <h3
                className="font-mono text-xs font-semibold uppercase tracking-[0.12em]"
                style={{ color: 'var(--text-main)' }}
              >
                Open Source &amp; Releases
              </h3>
              <ul className="mt-3 space-y-2 text-sm" style={{ color: 'var(--text-secondary)' }}>
                <li>
                  <a
                    href={LINKS.githubRepo}
                    target="_blank"
                    rel="noopener noreferrer"
                    className="inline-flex items-center gap-1 hover:underline"
                  >
                    <span>GitHub Repository</span>
                    <ExternalLink className="h-3 w-3" aria-hidden="true" />
                  </a>
                </li>
                <li>
                  <a
                    href={LINKS.discussions}
                    target="_blank"
                    rel="noopener noreferrer"
                    className="inline-flex items-center gap-1 hover:underline"
                  >
                    <span>Community (Discussions)</span>
                    <ExternalLink className="h-3 w-3" aria-hidden="true" />
                  </a>
                </li>
                <li>
                  <a
                    href={LINKS.releasePage}
                    target="_blank"
                    rel="noopener noreferrer"
                    className="inline-flex items-center gap-1 hover:underline"
                  >
                    <span>{RELEASE_META.version} Release Page</span>
                    <ExternalLink className="h-3 w-3" aria-hidden="true" />
                  </a>
                </li>
                <li>
                  <a
                    href={LINKS.privacyPolicy}
                    target="_blank"
                    rel="noopener noreferrer"
                    className="inline-flex items-center gap-1 hover:underline"
                  >
                    <span>Privacy Policy (PRIVACY.md)</span>
                    <ExternalLink className="h-3 w-3" aria-hidden="true" />
                  </a>
                </li>
                <li>
                  <a
                    href={LINKS.license}
                    target="_blank"
                    rel="noopener noreferrer"
                    className="inline-flex items-center gap-1 hover:underline"
                  >
                    <span>MIT License</span>
                    <ExternalLink className="h-3 w-3" aria-hidden="true" />
                  </a>
                </li>
              </ul>
            </div>
          </div>

          <div
            className="mt-10 flex flex-col gap-2 border-t pt-6 text-xs sm:flex-row sm:items-center sm:justify-between"
            style={{
              borderColor: 'var(--border-subtle)',
              color: 'var(--text-muted)',
            }}
          >
            <p>© 2026 TYME Contributors · Released under the MIT License.</p>
            <p>Internal technical repository: dev-w-ved/MindTrack</p>
          </div>
        </div>
      </footer>
    </>
  );
}
