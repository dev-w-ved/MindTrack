import { Activity, FolderArchive, SlidersHorizontal } from 'lucide-react';

const STEPS = [
  {
    number: '01',
    title: 'Download & extract the Portable ZIP',
    description:
      'Grab the self-contained Windows x64 archive from GitHub Releases, extract it to a folder of your choice, and launch MindTrack.exe—no installer wizard or cloud sign-in required.',
    detail: 'Self-contained .NET 10 runtime included',
    icon: FolderArchive,
  },
  {
    number: '02',
    title: 'Track active time automatically',
    description:
      'TYME listens to Win32 foreground window events and idle signals locally, separating genuine active work from idle away time. Connect the optional Chrome/Edge extension for domain context.',
    detail: 'Stored locally in SQLite WAL mode',
    icon: Activity,
  },
  {
    number: '03',
    title: 'Stay intentional every day',
    description:
      'Launch Focus Mode timers, set gentle daily limits per app or site, follow active-only break prompts, and inspect your Wellbeing Score or export CSV/PDF summaries.',
    detail: 'You stay in complete control of your records',
    icon: SlidersHorizontal,
  },
] as const;

export function HowItWorks() {
  return (
    <section
      id="how-it-works"
      className="reveal-section scroll-mt-16 border-t py-20 sm:py-24"
      style={{
        borderColor: 'var(--border-subtle)',
        backgroundColor: 'var(--bg-secondary)',
      }}
    >
      <div className="mx-auto max-w-6xl px-4 sm:px-6 lg:px-8">
        <div className="mx-auto max-w-2xl text-center">
          <p
            className="font-mono text-xs font-semibold uppercase tracking-[0.14em]"
            style={{ color: 'var(--accent)' }}
          >
            How It Works
          </p>
          <h2
            className="mt-2 text-3xl font-bold tracking-tight sm:text-4xl"
            style={{ color: 'var(--text-main)' }}
          >
            Up and running in under two minutes.
          </h2>
          <p className="mt-3 text-base" style={{ color: 'var(--text-secondary)' }}>
            Simple local setup from first download to daily digital balance.
          </p>
        </div>

        <div className="mt-12 grid grid-cols-1 gap-6 md:grid-cols-3">
          {STEPS.map((step) => {
            const Icon = step.icon;
            return (
              <article
                key={step.number}
                className="relative flex flex-col justify-between rounded-2xl border p-6"
                style={{
                  borderColor: 'var(--border-subtle)',
                  backgroundColor: 'var(--bg-card)',
                }}
              >
                <div>
                  <div className="flex items-center justify-between">
                    <span
                      className="font-mono text-xs font-bold tracking-wider"
                      style={{ color: 'var(--accent)' }}
                    >
                      STEP {step.number}
                    </span>
                    <div
                      className="inline-flex h-10 w-10 items-center justify-center rounded-xl border"
                      style={{
                        borderColor: 'var(--accent-border)',
                        backgroundColor: 'var(--accent-soft)',
                        color: 'var(--accent)',
                      }}
                    >
                      <Icon className="h-5 w-5" aria-hidden="true" />
                    </div>
                  </div>

                  <h3 className="mt-5 text-lg font-semibold" style={{ color: 'var(--text-main)' }}>
                    {step.title}
                  </h3>
                  <p
                    className="mt-2 text-sm leading-relaxed"
                    style={{ color: 'var(--text-secondary)' }}
                  >
                    {step.description}
                  </p>
                </div>

                <div
                  className="mt-6 rounded-lg border px-3 py-2 font-mono text-xs"
                  style={{
                    borderColor: 'var(--border-subtle)',
                    backgroundColor: 'var(--bg-secondary)',
                    color: 'var(--text-secondary)',
                  }}
                >
                  {step.detail}
                </div>
              </article>
            );
          })}
        </div>
      </div>
    </section>
  );
}
