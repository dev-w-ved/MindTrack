import {
  Activity,
  BarChart3,
  Check,
  Coffee,
  Globe,
  Lock,
  ShieldAlert,
  Sparkles,
  Target,
} from 'lucide-react';
import { FEATURES, type FeatureItem } from '../data/tymeContent';

function renderFeatureIcon(iconName: FeatureItem['iconName']) {
  const iconProps = { className: 'h-5 w-5', 'aria-hidden': true as const };
  switch (iconName) {
    case 'activity':
      return <Activity {...iconProps} />;
    case 'target':
      return <Target {...iconProps} />;
    case 'shield-alert':
      return <ShieldAlert {...iconProps} />;
    case 'globe':
      return <Globe {...iconProps} />;
    case 'sparkles':
      return <Sparkles {...iconProps} />;
    case 'bar-chart':
      return <BarChart3 {...iconProps} />;
    case 'coffee':
      return <Coffee {...iconProps} />;
    case 'lock':
      return <Lock {...iconProps} />;
  }
}

export function Features() {
  return (
    <section
      id="features"
      className="reveal-section scroll-mt-16 border-t py-20 sm:py-24"
      style={{
        borderColor: 'var(--border-subtle)',
        backgroundColor: 'var(--bg-secondary)',
      }}
    >
      <div className="mx-auto max-w-6xl px-4 sm:px-6 lg:px-8">
        <div className="max-w-2xl">
          <p
            className="font-mono text-xs font-semibold uppercase tracking-[0.14em]"
            style={{ color: 'var(--accent)' }}
          >
            Core Capabilities
          </p>
          <h2
            className="mt-2 text-3xl font-bold tracking-tight sm:text-4xl"
            style={{ color: 'var(--text-main)' }}
          >
            Designed for clarity, focus, and daily control.
          </h2>
          <p className="mt-3 text-base" style={{ color: 'var(--text-secondary)' }}>
            Everything in TYME works natively on Windows—tracking active time accurately, guarding
            deep work, and giving you clear local reports without bloat.
          </p>
        </div>

        <div className="mt-12 grid grid-cols-1 gap-5 md:grid-cols-2 xl:grid-cols-4">
          {FEATURES.map((feature) => (
            <article
              key={feature.id}
              className="flex flex-col rounded-2xl border p-6 transition-all duration-200 hover:-translate-y-0.5"
              style={{
                borderColor: 'var(--border-subtle)',
                backgroundColor: 'var(--bg-card)',
              }}
            >
              <div className="flex items-start justify-between gap-3">
                <div
                  className="inline-flex h-10 w-10 items-center justify-center rounded-xl border"
                  style={{
                    borderColor: 'var(--accent-border)',
                    backgroundColor: 'var(--accent-soft)',
                    color: 'var(--accent)',
                  }}
                >
                  {renderFeatureIcon(feature.iconName)}
                </div>

                {feature.badge && (
                  <span
                    className="rounded-full border px-2.5 py-0.5 text-[11px] font-medium"
                    style={{
                      borderColor: 'var(--border-strong)',
                      backgroundColor: 'var(--bg-elevated)',
                      color: 'var(--text-secondary)',
                    }}
                  >
                    {feature.badge}
                  </span>
                )}
              </div>

              <h3 className="mt-5 text-lg font-semibold" style={{ color: 'var(--text-main)' }}>
                {feature.title}
              </h3>
              <p className="mt-1 text-sm font-medium" style={{ color: 'var(--accent)' }}>
                {feature.subtitle}
              </p>

              <ul className="mt-4 space-y-2.5 text-sm" style={{ color: 'var(--text-secondary)' }}>
                {feature.bullets.map((bullet) => (
                  <li key={bullet} className="flex items-start gap-2">
                    <Check
                      className="mt-0.5 h-4 w-4 shrink-0"
                      style={{ color: 'var(--accent)' }}
                      aria-hidden="true"
                    />
                    <span>{bullet}</span>
                  </li>
                ))}
              </ul>
            </article>
          ))}
        </div>
      </div>
    </section>
  );
}
