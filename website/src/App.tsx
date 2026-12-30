import { useEffect, useState } from 'react';
import { AboutFooter } from './components/AboutFooter';
import { DownloadSection } from './components/DownloadSection';
import { FaqSection } from './components/FaqSection';
import { Features } from './components/Features';
import { Hero } from './components/Hero';
import { HowItWorks } from './components/HowItWorks';
import { Navbar } from './components/Navbar';
import { PrivacySecurity } from './components/PrivacySecurity';
import { ProductShowcase } from './components/ProductShowcase';

const TRACKED_SECTION_IDS = ['features', 'showcase', 'how-it-works', 'privacy', 'faq'] as const;

export function App() {
  const [isDark, setIsDark] = useState<boolean>(() => {
    if (typeof window === 'undefined') return true;
    const saved = window.localStorage.getItem('tyme-theme');
    if (saved === 'light') return false;
    return true;
  });

  const [activeSection, setActiveSection] = useState<string>('');

  useEffect(() => {
    document.documentElement.classList.toggle('dark', isDark);
    window.localStorage.setItem('tyme-theme', isDark ? 'dark' : 'light');

    const themeColorMeta = document.querySelector('meta[name="theme-color"]');
    if (themeColorMeta) {
      themeColorMeta.setAttribute('content', isDark ? '#101010' : '#f7f7f7');
    }
  }, [isDark]);

  useEffect(() => {
    const revealEls = Array.from(document.querySelectorAll<HTMLElement>('.reveal-section'));
    const prefersReducedMotion =
      typeof window !== 'undefined' &&
      window.matchMedia('(prefers-reduced-motion: reduce)').matches;

    if (prefersReducedMotion || typeof IntersectionObserver === 'undefined') {
      revealEls.forEach((el) => el.classList.add('is-visible'));
    } else {
      const revealObserver = new IntersectionObserver(
        (entries) => {
          entries.forEach((entry) => {
            if (entry.isIntersecting) {
              entry.target.classList.add('is-visible');
              revealObserver.unobserve(entry.target);
            }
          });
        },
        { threshold: 0.08, rootMargin: '0px 0px -32px 0px' }
      );

      revealEls.forEach((el) => revealObserver.observe(el));

      const sectionEls = TRACKED_SECTION_IDS.map((id) => document.getElementById(id)).filter(
        (el): el is HTMLElement => el !== null
      );

      const navObserver = new IntersectionObserver(
        (entries) => {
          const visible = entries
            .filter((entry) => entry.isIntersecting)
            .sort((a, b) => b.intersectionRatio - a.intersectionRatio);
          if (visible[0]?.target.id) {
            setActiveSection(visible[0].target.id);
          }
        },
        { rootMargin: '-25% 0px -55% 0px', threshold: [0.1, 0.35] }
      );

      sectionEls.forEach((el) => navObserver.observe(el));

      return () => {
        revealObserver.disconnect();
        navObserver.disconnect();
      };
    }

    return undefined;
  }, []);

  return (
    <div className="min-h-screen">
      <a
        href="#main-content"
        className="sr-only fixed left-4 top-4 z-[60] rounded-lg px-4 py-2 text-sm font-semibold focus:not-sr-only"
        style={{
          backgroundColor: 'var(--accent)',
          color: 'var(--accent-ink)',
        }}
      >
        Skip to content
      </a>

      <Navbar
        isDark={isDark}
        onToggleTheme={() => setIsDark((prev) => !prev)}
        activeSection={activeSection}
      />

      <main id="main-content">
        <Hero siteThemeIsDark={isDark} />
        <Features />
        <ProductShowcase />
        <HowItWorks />
        <DownloadSection />
        <PrivacySecurity />
        <FaqSection />
        <AboutFooter />
      </main>
    </div>
  );
}

export default App;
