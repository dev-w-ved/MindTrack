import { useEffect, useRef, useState, type FocusEvent } from 'react';
import { Download, ExternalLink, Menu, Moon, Sun, X } from 'lucide-react';
import { LINKS, assetUrl } from '../data/tymeContent';

interface NavbarProps {
  isDark: boolean;
  onToggleTheme: () => void;
  activeSection: string;
}

const NAV_ITEMS = [
  { id: 'features', label: 'Features', href: '#features' },
  { id: 'showcase', label: 'Product', href: '#showcase' },
  { id: 'how-it-works', label: 'How It Works', href: '#how-it-works' },
  { id: 'privacy', label: 'Privacy', href: '#privacy' },
  { id: 'faq', label: 'FAQ', href: '#faq' },
] as const;

function GitHubMark() {
  return (
    <svg viewBox="0 0 24 24" className="h-4 w-4 fill-current" aria-hidden="true">
      <path d="M12 0C5.37 0 0 5.37 0 12c0 5.31 3.435 9.795 8.205 11.385.6.105.825-.255.825-.57 0-.285-.015-1.23-.015-2.235-3.015.555-3.795-.735-4.035-1.41-.135-.345-.72-1.41-1.23-1.695-.42-.225-1.02-.78-.015-.795.945-.015 1.62.87 1.845 1.23 1.08 1.815 2.805 1.305 3.495.99.105-.78.42-1.305.765-1.605-2.67-.3-5.46-1.335-5.46-5.925 0-1.305.465-2.385 1.23-3.225-.12-.3-.54-1.53.12-3.18 0 0 1.005-.315 3.3 1.23.96-.27 1.98-.405 3-.405s2.04.135 3 .405c2.295-1.56 3.3-1.23 3.3-1.23.66 1.65.24 2.88.12 3.18.765.84 1.23 1.905 1.23 3.225 0 4.605-2.805 5.625-5.475 5.925.435.375.81 1.095.81 2.22 0 1.605-.015 2.895-.015 3.3 0 .315.225.69.825.57A12.02 12.02 0 0 0 24 12c0-6.63-5.37-12-12-12Z" />
    </svg>
  );
}

function focusSectionTarget(sectionId: string) {
  const target = document.getElementById(sectionId);
  if (!target) return;
  if (!target.hasAttribute('tabindex')) {
    target.setAttribute('tabindex', '-1');
  }
  target.focus({ preventScroll: true });
}

export function Navbar({ isDark, onToggleTheme, activeSection }: NavbarProps) {
  const [mobileOpen, setMobileOpen] = useState(false);
  const headerRef = useRef<HTMLElement>(null);
  const homeLinkRef = useRef<HTMLAnchorElement>(null);
  const mobileMenuRef = useRef<HTMLDivElement>(null);
  const toggleButtonRef = useRef<HTMLButtonElement>(null);
  const firstMobileLinkRef = useRef<HTMLAnchorElement>(null);
  const wasOpenRef = useRef(false);

  // Move focus into the disclosure menu when opened
  useEffect(() => {
    if (mobileOpen && !wasOpenRef.current) {
      firstMobileLinkRef.current?.focus();
    }
    wasOpenRef.current = mobileOpen;
  }, [mobileOpen]);

  useEffect(() => {
    if (!mobileOpen) return;

    const handleKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault();
        setMobileOpen(false);
        toggleButtonRef.current?.focus();
      }
    };

    const handlePointerDown = (e: MouseEvent) => {
      if (headerRef.current && !headerRef.current.contains(e.target as Node)) {
        const activeInsideMenu = mobileMenuRef.current?.contains(document.activeElement) ?? false;
        setMobileOpen(false);
        if (activeInsideMenu) {
          requestAnimationFrame(() => {
            if (!document.activeElement || document.activeElement === document.body) {
              toggleButtonRef.current?.focus();
            }
          });
        }
      }
    };

    const mediaQuery = window.matchMedia('(min-width: 1024px)');
    const handleViewportChange = (e: MediaQueryListEvent) => {
      if (e.matches) {
        const focusWasOnMobileUi =
          (mobileMenuRef.current?.contains(document.activeElement) ?? false) ||
          document.activeElement === toggleButtonRef.current;
        setMobileOpen(false);
        if (focusWasOnMobileUi) {
          homeLinkRef.current?.focus();
        }
      }
    };

    window.addEventListener('keydown', handleKeyDown);
    document.addEventListener('mousedown', handlePointerDown);
    mediaQuery.addEventListener('change', handleViewportChange);

    return () => {
      window.removeEventListener('keydown', handleKeyDown);
      document.removeEventListener('mousedown', handlePointerDown);
      mediaQuery.removeEventListener('change', handleViewportChange);
    };
  }, [mobileOpen]);

  const handleHeaderBlur = (e: FocusEvent<HTMLElement>) => {
    if (!mobileOpen) return;
    if (e.relatedTarget instanceof Node && !headerRef.current?.contains(e.relatedTarget)) {
      setMobileOpen(false);
    }
  };

  const handleToggleMenu = () => {
    setMobileOpen((prev) => !prev);
  };

  const handleSelectAnchor = (sectionId: string, wasInsideMobileMenu: boolean) => {
    setMobileOpen(false);
    if (wasInsideMobileMenu) {
      requestAnimationFrame(() => focusSectionTarget(sectionId));
    }
  };

  const handleSelectExternalInMobile = () => {
    setMobileOpen(false);
    toggleButtonRef.current?.focus();
  };

  return (
    <header
      ref={headerRef}
      onBlur={handleHeaderBlur}
      className="sticky top-0 z-50 border-b backdrop-blur-md transition-colors duration-200"
      style={{
        backgroundColor: 'var(--nav-glass)',
        borderColor: 'var(--border-subtle)',
      }}
    >
      <div className="mx-auto flex h-16 max-w-6xl items-center justify-between gap-2 px-4 sm:px-6 lg:px-8">
        <a
          ref={homeLinkRef}
          href="#top"
          onClick={() => handleSelectAnchor('top', mobileOpen)}
          className="flex shrink-0 items-center gap-2.5 text-sm font-semibold tracking-tight transition-opacity hover:opacity-85"
          style={{ color: 'var(--text-main)' }}
          aria-label="TYME Home"
        >
          <img
            src={assetUrl('/tyme-icon.png')}
            alt=""
            width={32}
            height={32}
            className="h-8 w-8 rounded-lg border object-cover"
            style={{ borderColor: 'var(--border-strong)' }}
          />
          <span className="font-mono text-base font-bold tracking-[0.12em]">TYME</span>
          <span
            className="hidden rounded-full border px-2 py-0.5 text-[11px] font-medium lg:inline-block"
            style={{
              borderColor: 'var(--border-subtle)',
              color: 'var(--text-secondary)',
              backgroundColor: 'var(--bg-card)',
            }}
          >
            v0.1.0 Beta
          </span>
        </a>

        <nav className="hidden items-center gap-1 lg:flex" aria-label="Primary navigation">
          {NAV_ITEMS.map((item) => {
            const isActive = activeSection === item.id;
            return (
              <a
                key={item.id}
                href={item.href}
                aria-current={isActive ? 'location' : undefined}
                className="rounded-lg px-2.5 py-1.5 text-sm font-medium transition-colors"
                style={{
                  color: isActive ? 'var(--text-main)' : 'var(--text-secondary)',
                  backgroundColor: isActive ? 'var(--bg-elevated)' : 'transparent',
                }}
              >
                {item.label}
              </a>
            );
          })}
          <a
            href={LINKS.discussions}
            target="_blank"
            rel="noopener noreferrer"
            className="inline-flex items-center gap-1 rounded-lg px-2.5 py-1.5 text-sm font-medium [color:var(--text-secondary)] transition-colors hover:[background-color:var(--bg-elevated)] hover:[color:var(--text-main)]"
            aria-label="Join TYME Community on GitHub Discussions (opens in new tab)"
          >
            <span>Community</span>
            <ExternalLink className="h-3 w-3" aria-hidden="true" />
          </a>
        </nav>

        <div className="flex shrink-0 items-center gap-1.5 sm:gap-2">
          <a
            href={LINKS.githubRepo}
            target="_blank"
            rel="noopener noreferrer"
            className="hidden items-center gap-1.5 rounded-lg border px-3 py-1.5 text-sm font-medium transition-colors hover:opacity-90 sm:inline-flex"
            style={{
              borderColor: 'var(--border-subtle)',
              color: 'var(--text-secondary)',
              backgroundColor: 'var(--bg-card)',
            }}
            aria-label="View TYME source code on GitHub (opens in new tab)"
          >
            <GitHubMark />
            <span>GitHub</span>
          </a>

          <button
            type="button"
            onClick={onToggleTheme}
            className="inline-flex h-9 w-9 items-center justify-center rounded-lg border transition-colors hover:opacity-90"
            style={{
              borderColor: 'var(--border-subtle)',
              backgroundColor: 'var(--bg-card)',
              color: 'var(--text-main)',
            }}
            aria-label={isDark ? 'Switch to light theme' : 'Switch to dark theme'}
            aria-pressed={!isDark}
            title={isDark ? 'Switch to light theme' : 'Switch to dark theme'}
          >
            {isDark ? (
              <Sun className="h-4 w-4" aria-hidden="true" />
            ) : (
              <Moon className="h-4 w-4" aria-hidden="true" />
            )}
          </button>

          <a
            href="#download"
            onClick={() => handleSelectAnchor('download', mobileOpen)}
            className="inline-flex items-center gap-1.5 rounded-lg px-3 py-2 text-xs font-semibold transition-transform duration-150 hover:-translate-y-px sm:px-3.5 sm:text-sm"
            style={{
              backgroundColor: 'var(--accent)',
              color: 'var(--accent-ink)',
            }}
          >
            <Download className="h-4 w-4" aria-hidden="true" />
            <span>Download</span>
          </a>

          <button
            ref={toggleButtonRef}
            type="button"
            onClick={handleToggleMenu}
            className="inline-flex h-9 w-9 items-center justify-center rounded-lg border lg:hidden"
            style={{
              borderColor: 'var(--border-subtle)',
              backgroundColor: 'var(--bg-card)',
              color: 'var(--text-main)',
            }}
            aria-expanded={mobileOpen}
            aria-controls="mobile-nav-menu"
            aria-label={mobileOpen ? 'Close navigation menu' : 'Open navigation menu'}
          >
            {mobileOpen ? (
              <X className="h-4 w-4" aria-hidden="true" />
            ) : (
              <Menu className="h-4 w-4" aria-hidden="true" />
            )}
          </button>
        </div>
      </div>

      {mobileOpen && (
        <div
          id="mobile-nav-menu"
          ref={mobileMenuRef}
          className="border-t px-4 py-4 lg:hidden"
          style={{
            borderColor: 'var(--border-subtle)',
            backgroundColor: 'var(--bg-secondary)',
          }}
        >
          <nav className="flex flex-col gap-1" aria-label="Mobile navigation">
            {NAV_ITEMS.map((item, index) => (
              <a
                key={item.id}
                ref={index === 0 ? firstMobileLinkRef : undefined}
                href={item.href}
                onClick={() => handleSelectAnchor(item.id, true)}
                aria-current={activeSection === item.id ? 'location' : undefined}
                className="rounded-lg px-3 py-2.5 text-sm font-medium transition-colors"
                style={{
                  color: activeSection === item.id ? 'var(--text-main)' : 'var(--text-secondary)',
                  backgroundColor: activeSection === item.id ? 'var(--bg-card)' : 'transparent',
                }}
              >
                {item.label}
              </a>
            ))}
            <a
              href={LINKS.discussions}
              target="_blank"
              rel="noopener noreferrer"
              onClick={handleSelectExternalInMobile}
              className="mt-1 inline-flex items-center justify-between rounded-lg px-3 py-2.5 text-sm font-medium [color:var(--text-main)] transition-colors hover:[background-color:var(--bg-card)]"
            >
              <span>Community Discussions</span>
              <ExternalLink className="h-3.5 w-3.5" aria-hidden="true" />
            </a>
            <a
              href={LINKS.githubRepo}
              target="_blank"
              rel="noopener noreferrer"
              onClick={handleSelectExternalInMobile}
              className="mt-2 inline-flex items-center gap-2 rounded-lg border px-3 py-2.5 text-sm font-medium"
              style={{
                borderColor: 'var(--border-subtle)',
                color: 'var(--text-main)',
                backgroundColor: 'var(--bg-card)',
              }}
            >
              <GitHubMark />
              <span>GitHub Repository</span>
            </a>
          </nav>
        </div>
      )}
    </header>
  );
}
