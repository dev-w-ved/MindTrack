import {
  AlertTriangle,
  Download,
  ExternalLink,
  FolderArchive,
  GitBranch,
  ShieldCheck,
} from 'lucide-react';
import { LINKS, RELEASE_META } from '../data/tymeContent';

export function DownloadSection() {
  return (
    <section
      id="download"
      className="reveal-section scroll-mt-16 border-t py-20 sm:py-24"
      style={{
        borderColor: 'var(--border-subtle)',
        backgroundColor: 'var(--bg-main)',
      }}
    >
      <div className="mx-auto max-w-6xl px-4 sm:px-6 lg:px-8">
        <div className="mx-auto max-w-2xl text-center">
          <p
            className="font-mono text-xs font-semibold uppercase tracking-[0.14em]"
            style={{ color: 'var(--accent)' }}
          >
            Download TYME
          </p>
          <h2
            className="mt-2 text-3xl font-bold tracking-tight sm:text-4xl"
            style={{ color: 'var(--text-main)' }}
          >
            Take control of your time.
          </h2>
          <p className="mt-3 text-base" style={{ color: 'var(--text-secondary)' }}>
            Choose the ready-to-run Windows Portable ZIP if you want to use TYME right away, or
            inspect the GitHub repository if you want source code and build scripts.
          </p>
        </div>

        <div className="mt-12 grid grid-cols-1 gap-6 lg:grid-cols-12">
          {/* Option 1: Portable ZIP (Recommended) */}
          <div
            className="flex flex-col justify-between rounded-2xl border p-6 sm:p-8 lg:col-span-7"
            style={{
              borderColor: 'var(--accent-border)',
              backgroundColor: 'var(--bg-card)',
            }}
          >
            <div>
              <div className="flex flex-wrap items-center justify-between gap-2">
                <span
                  className="inline-flex items-center gap-1.5 rounded-full px-3 py-1 text-xs font-semibold"
                  style={{
                    backgroundColor: 'var(--accent)',
                    color: 'var(--accent-ink)',
                  }}
                >
                  <FolderArchive className="h-3.5 w-3.5" aria-hidden="true" />
                  <span>Recommended for Windows users</span>
                </span>
                <span
                  className="font-mono text-xs font-medium"
                  style={{ color: 'var(--text-secondary)' }}
                >
                  {RELEASE_META.version} · {RELEASE_META.zipSize}
                </span>
              </div>

              <h3
                className="mt-5 text-2xl font-bold tracking-tight"
                style={{ color: 'var(--text-main)' }}
              >
                Download Portable ZIP
              </h3>
              <p className="mt-2 text-sm leading-relaxed" style={{ color: 'var(--text-secondary)' }}>
                Self-contained Windows desktop release bundling TYME (
                <code className="text-xs">MindTrack.exe</code>), the .NET 10 runtime, Native
                Messaging host, and optional Chromium extension folder. No separate .NET
                installation required.
              </p>

              <dl
                className="mt-5 grid grid-cols-1 gap-3 rounded-xl border p-4 text-xs sm:grid-cols-2"
                style={{
                  borderColor: 'var(--border-subtle)',
                  backgroundColor: 'var(--bg-secondary)',
                }}
              >
                <div>
                  <dt style={{ color: 'var(--text-muted)' }}>Package File</dt>
                  <dd
                    className="mt-0.5 break-all font-mono font-medium"
                    style={{ color: 'var(--text-main)' }}
                  >
                    {RELEASE_META.zipFilename}
                  </dd>
                </div>
                <div>
                  <dt style={{ color: 'var(--text-muted)' }}>System Requirements</dt>
                  <dd className="mt-0.5 font-medium" style={{ color: 'var(--text-main)' }}>
                    {RELEASE_META.requirements}
                  </dd>
                </div>
              </dl>

              <ol className="mt-5 space-y-2 text-sm" style={{ color: 'var(--text-secondary)' }}>
                <li>1. Download and extract the entire ZIP archive to a permanent folder.</li>
                <li>
                  2. Run <code className="text-xs font-semibold">MindTrack.exe</code> to launch TYME
                  and review the local tracking notice.
                </li>
                <li>
                  3. Verify integrity anytime against the published SHA-256 checksums file below.
                </li>
              </ol>
            </div>

            <div className="mt-7 space-y-3">
              <a
                href={LINKS.portableZip}
                className="inline-flex w-full items-center justify-center gap-2 rounded-xl px-6 py-3.5 text-center text-sm font-semibold transition-transform duration-150 hover:-translate-y-0.5 sm:text-base"
                style={{
                  backgroundColor: 'var(--accent)',
                  color: 'var(--accent-ink)',
                }}
              >
                <Download className="h-4 w-4 shrink-0" aria-hidden="true" />
                <span>
                  Download Portable ZIP ({RELEASE_META.version} · {RELEASE_META.zipSize})
                </span>
              </a>

              <div className="flex flex-wrap items-center justify-center gap-4 pt-1 text-xs font-medium">
                <a
                  href={LINKS.releasePage}
                  target="_blank"
                  rel="noopener noreferrer"
                  className="inline-flex items-center gap-1 underline-offset-4 hover:underline"
                  style={{ color: 'var(--text-main)' }}
                >
                  <span>View {RELEASE_META.version} release notes</span>
                  <ExternalLink className="h-3 w-3" aria-hidden="true" />
                </a>
                <a
                  href={LINKS.sha256Sums}
                  target="_blank"
                  rel="noopener noreferrer"
                  className="inline-flex items-center gap-1 underline-offset-4 hover:underline"
                  style={{ color: 'var(--text-secondary)' }}
                >
                  <ShieldCheck className="h-3.5 w-3.5" aria-hidden="true" />
                  <span>SHA256SUMS.txt</span>
                </a>
                <a
                  href={LINKS.releaseManifest}
                  target="_blank"
                  rel="noopener noreferrer"
                  className="inline-flex items-center gap-1 underline-offset-4 hover:underline"
                  style={{ color: 'var(--text-secondary)' }}
                >
                  <span>Build Manifest (JSON)</span>
                </a>
              </div>
            </div>
          </div>

          {/* Option 2: GitHub Source Code */}
          <div
            className="flex flex-col justify-between rounded-2xl border p-6 sm:p-8 lg:col-span-5"
            style={{
              borderColor: 'var(--border-subtle)',
              backgroundColor: 'var(--bg-card)',
            }}
          >
            <div>
              <span
                className="inline-flex items-center gap-1.5 rounded-full border px-3 py-1 text-xs font-medium"
                style={{
                  borderColor: 'var(--border-strong)',
                  backgroundColor: 'var(--bg-elevated)',
                  color: 'var(--text-secondary)',
                }}
              >
                <GitBranch className="h-3.5 w-3.5" aria-hidden="true" />
                <span>For developers &amp; contributors</span>
              </span>

              <h3
                className="mt-5 text-2xl font-bold tracking-tight"
                style={{ color: 'var(--text-main)' }}
              >
                Get it from GitHub
              </h3>
              <p className="mt-2 text-sm leading-relaxed" style={{ color: 'var(--text-secondary)' }}>
                Audit every line of C#, inspect the SQLite schema and recovery journal, run the
                automated test suite, or build TYME from source using the .NET 10 SDK.
              </p>

              <div
                className="mt-5 rounded-xl border p-4 text-xs"
                style={{
                  borderColor: 'var(--border-subtle)',
                  backgroundColor: 'var(--bg-secondary)',
                  color: 'var(--text-secondary)',
                }}
              >
                <p className="font-semibold" style={{ color: 'var(--text-main)' }}>
                  Portable ZIP vs. GitHub Source
                </p>
                <ul className="mt-2 space-y-1.5">
                  <li>
                    <strong style={{ color: 'var(--text-main)' }}>Portable ZIP:</strong> Ready to
                    extract and run on Windows immediately. Best for most users.
                  </li>
                  <li>
                    <strong style={{ color: 'var(--text-main)' }}>GitHub Repo:</strong> Raw source
                    code (<code className="text-[11px]">MindTrack.sln</code>), tests, documentation,
                    and build scripts. Requires .NET 10 SDK to compile.
                  </li>
                </ul>
              </div>
            </div>

            <div className="mt-7 space-y-3">
              <a
                href={LINKS.githubRepo}
                target="_blank"
                rel="noopener noreferrer"
                className="inline-flex w-full items-center justify-center gap-2 rounded-xl border px-5 py-3.5 text-sm font-semibold transition-colors hover:opacity-90"
                style={{
                  borderColor: 'var(--border-strong)',
                  backgroundColor: 'var(--bg-elevated)',
                  color: 'var(--text-main)',
                }}
              >
                <span>Open GitHub Repository</span>
                <ExternalLink className="h-4 w-4" aria-hidden="true" />
              </a>
              <div className="flex items-center justify-center gap-4 pt-1 text-xs">
                <a
                  href={LINKS.changelog}
                  target="_blank"
                  rel="noopener noreferrer"
                  className="underline-offset-4 hover:underline"
                  style={{ color: 'var(--text-secondary)' }}
                >
                  Read CHANGELOG.md
                </a>
                <a
                  href={LINKS.allReleases}
                  target="_blank"
                  rel="noopener noreferrer"
                  className="underline-offset-4 hover:underline"
                  style={{ color: 'var(--text-secondary)' }}
                >
                  All GitHub Releases
                </a>
              </div>
            </div>
          </div>
        </div>

        {/* Unsigned Beta / SmartScreen Disclosure */}
        <div
          className="mt-6 flex items-start gap-3.5 rounded-2xl border p-5 text-sm"
          style={{
            borderColor: 'var(--border-strong)',
            backgroundColor: 'var(--bg-secondary)',
          }}
        >
          <AlertTriangle
            className="mt-0.5 h-5 w-5 shrink-0"
            style={{ color: 'var(--accent)' }}
            aria-hidden="true"
          />
          <div style={{ color: 'var(--text-secondary)' }}>
            <p className="font-semibold" style={{ color: 'var(--text-main)' }}>
              Beta release transparency: Unsigned Windows executable
            </p>
            <p className="mt-1 leading-relaxed">
              <strong>TYME {RELEASE_META.version}</strong> is an unsigned pre-release build (notice
              the <code className="text-xs">UNSIGNED-DEV</code> tag in the filename). Windows
              SmartScreen may display an &ldquo;Unknown Publisher&rdquo; warning on first run until
              a code-signing certificate is provisioned for a future v1.0 release. You can verify the
              downloaded archive against{' '}
              <a
                href={LINKS.sha256Sums}
                target="_blank"
                rel="noopener noreferrer"
                className="break-all underline underline-offset-4"
                style={{ color: 'var(--accent)' }}
              >
                TYME-{RELEASE_META.version}-UNSIGNED-DEV-SHA256SUMS.txt
              </a>{' '}
              or build directly from the public GitHub source.
            </p>
          </div>
        </div>
      </div>
    </section>
  );
}
