import { useState } from 'react';
import { CheckCircle2 } from 'lucide-react';
import { SHOWCASE_SCREENS, assetUrl } from '../data/tymeContent';

export function ProductShowcase() {
  const [selectedId, setSelectedId] = useState<string>(SHOWCASE_SCREENS[0].id);

  const handleSelectScreen = (id: string) => {
    setSelectedId(id);
    const el = document.getElementById(`screen-${id}`);
    if (el) {
      const prefersReduced = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
      el.scrollIntoView({ behavior: prefersReduced ? 'auto' : 'smooth', block: 'center' });
    }
  };

  return (
    <section
      id="showcase"
      className="reveal-section scroll-mt-16 border-t py-20 sm:py-24"
      style={{
        borderColor: 'var(--border-subtle)',
        backgroundColor: 'var(--bg-main)',
      }}
    >
      <div className="mx-auto max-w-6xl px-4 sm:px-6 lg:px-8">
        <div className="flex flex-col gap-6 lg:flex-row lg:items-end lg:justify-between">
          <div className="max-w-2xl">
            <p
              className="font-mono text-xs font-semibold uppercase tracking-[0.14em]"
              style={{ color: 'var(--accent)' }}
            >
              Product Walkthrough
            </p>
            <h2
              className="mt-2 text-3xl font-bold tracking-tight sm:text-4xl"
              style={{ color: 'var(--text-main)' }}
            >
              A clearer picture of your digital life.
            </h2>
            <p className="mt-3 text-base" style={{ color: 'var(--text-secondary)' }}>
              Explore genuine screens from TYME v0.1.0—built for calm focus in Obsidian Dark and
              balanced readability in Warm Stone Light.
            </p>
          </div>

          <div
            className="flex flex-wrap gap-1.5 rounded-xl border p-1.5"
            style={{
              borderColor: 'var(--border-subtle)',
              backgroundColor: 'var(--bg-card)',
            }}
            role="group"
            aria-label="Jump to product screenshot"
          >
            {SHOWCASE_SCREENS.map((screen) => {
              const isSelected = selectedId === screen.id;
              return (
                <button
                  key={screen.id}
                  type="button"
                  onClick={() => handleSelectScreen(screen.id)}
                  aria-pressed={isSelected}
                  className="rounded-lg px-3 py-1.5 text-xs font-semibold transition-colors"
                  style={{
                    backgroundColor: isSelected ? 'var(--accent)' : 'transparent',
                    color: isSelected ? 'var(--accent-ink)' : 'var(--text-secondary)',
                  }}
                >
                  {screen.tabLabel}
                </button>
              );
            })}
          </div>
        </div>

        <div className="mt-12 space-y-12 sm:space-y-16">
          {SHOWCASE_SCREENS.map((screen, index) => {
            const isEven = index % 2 === 0;
            const isHighlighted = selectedId === screen.id;

            return (
              <article
                key={screen.id}
                id={`screen-${screen.id}`}
                className="grid scroll-mt-20 items-center gap-8 rounded-2xl border p-5 transition-colors sm:p-7 lg:grid-cols-12 lg:gap-10"
                style={{
                  borderColor: isHighlighted ? 'var(--accent-border)' : 'var(--border-subtle)',
                  backgroundColor: 'var(--bg-card)',
                }}
              >
                <div className={`lg:col-span-5 ${isEven ? 'lg:order-1' : 'lg:order-2'}`}>
                  <div className="flex flex-wrap items-center gap-2">
                    <span
                      className="font-mono text-[11px] font-semibold uppercase tracking-[0.12em]"
                      style={{ color: 'var(--accent)' }}
                    >
                      {screen.label}
                    </span>
                    <span
                      className="rounded-full border px-2.5 py-0.5 text-[11px] font-medium"
                      style={{
                        borderColor: 'var(--border-subtle)',
                        backgroundColor: 'var(--bg-elevated)',
                        color: 'var(--text-secondary)',
                      }}
                    >
                      {screen.themeBadge}
                    </span>
                  </div>

                  <h3
                    className="mt-3 text-2xl font-bold tracking-tight"
                    style={{ color: 'var(--text-main)' }}
                  >
                    {screen.title}
                  </h3>

                  <p
                    className="mt-3 text-sm leading-relaxed sm:text-base"
                    style={{ color: 'var(--text-secondary)' }}
                  >
                    {screen.description}
                  </p>

                  <ul className="mt-5 space-y-2">
                    {screen.highlights.map((item) => (
                      <li
                        key={item}
                        className="flex items-center gap-2 text-sm font-medium"
                        style={{ color: 'var(--text-main)' }}
                      >
                        <CheckCircle2
                          className="h-4 w-4 shrink-0"
                          style={{ color: 'var(--accent)' }}
                          aria-hidden="true"
                        />
                        <span>{item}</span>
                      </li>
                    ))}
                  </ul>
                </div>

                <div className={`lg:col-span-7 ${isEven ? 'lg:order-2' : 'lg:order-1'}`}>
                  <div
                    className="overflow-hidden rounded-xl border shadow-lg"
                    style={{
                      borderColor: 'var(--border-strong)',
                      backgroundColor: 'var(--bg-main)',
                    }}
                  >
                    <img
                      src={assetUrl(screen.image)}
                      alt={screen.alt}
                      width={1550}
                      height={1025}
                      loading="lazy"
                      decoding="async"
                      className="block h-auto w-full object-cover"
                    />
                  </div>
                </div>
              </article>
            );
          })}
        </div>
      </div>
    </section>
  );
}
