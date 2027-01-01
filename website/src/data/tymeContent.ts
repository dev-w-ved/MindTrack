const REPO_URL = 'https://github.com/dev-w-ved/MindTrack';
const RELEASE_VERSION = 'v0.1.0';
const RELEASE_TAG = RELEASE_VERSION;
const ZIP_FILENAME = `TYME-${RELEASE_VERSION}-win-x64-portable-UNSIGNED-DEV.zip`;
const CHECKSUM_FILENAME = `TYME-${RELEASE_VERSION}-UNSIGNED-DEV-SHA256SUMS.txt`;
const MANIFEST_FILENAME = `TYME-${RELEASE_VERSION}-UNSIGNED-DEV-manifest.json`;
const RELEASE_DOWNLOAD_BASE = `${REPO_URL}/releases/download/${RELEASE_TAG}`;

export function assetUrl(path: string): string {
  const base = import.meta.env.BASE_URL || '/';
  const normalizedBase = base.endsWith('/') ? base : `${base}/`;
  const normalizedPath = path.startsWith('/') ? path.slice(1) : path;
  return `${normalizedBase}${normalizedPath}`;
}

export const LINKS = {
  githubRepo: REPO_URL,
  discussions: `${REPO_URL}/discussions`,
  releasePage: `${REPO_URL}/releases/tag/${RELEASE_TAG}`,
  allReleases: `${REPO_URL}/releases`,
  portableZip: `${RELEASE_DOWNLOAD_BASE}/${ZIP_FILENAME}`,
  sha256Sums: `${RELEASE_DOWNLOAD_BASE}/${CHECKSUM_FILENAME}`,
  releaseManifest: `${RELEASE_DOWNLOAD_BASE}/${MANIFEST_FILENAME}`,
  privacyPolicy: `${REPO_URL}/blob/master/PRIVACY.md`,
  readme: `${REPO_URL}/blob/master/README.md`,
  changelog: `${REPO_URL}/blob/master/CHANGELOG.md`,
  license: `${REPO_URL}/blob/master/LICENSE`,
} as const;

export const RELEASE_META = {
  version: RELEASE_VERSION,
  statusLabel: `${RELEASE_VERSION} · Unsigned Beta Pre-release`,
  zipFilename: ZIP_FILENAME,
  zipSize: '70.5 MB',
  requirements: 'Windows 10 (1809+) & Windows 11 · x64',
  license: 'MIT License',
} as const;

export interface FeatureItem {
  id: string;
  title: string;
  subtitle: string;
  badge?: string;
  iconName:
    | 'activity'
    | 'target'
    | 'shield-alert'
    | 'globe'
    | 'sparkles'
    | 'bar-chart'
    | 'coffee'
    | 'lock';
  bullets: string[];
}

export const FEATURES: FeatureItem[] = [
  {
    id: 'screen-time',
    title: 'Screen Time Tracking',
    subtitle: 'Understand where your time goes.',
    iconName: 'activity',
    bullets: [
      'Event-driven Win32 foreground app monitoring',
      'Separates active screen time from idle time',
      'Media, fullscreen, and controller grace awareness',
      'Session counts, launch history, and clock-hour splits',
    ],
  },
  {
    id: 'focus-mode',
    title: 'Focus Mode',
    subtitle: 'Make time for what matters.',
    iconName: 'target',
    bullets: [
      '15m, 25m, 45m, 60m presets plus custom timers',
      'Strict Shield (minimizes blocked apps) and Flexible reminders',
      'Post-focus break timer and daily completion streaks',
      'Persists checkpoints and recovers interrupted sessions',
    ],
  },
  {
    id: 'app-limits',
    title: 'Application Limits',
    subtitle: 'Build better digital habits.',
    iconName: 'shield-alert',
    bullets: [
      'Configure per-application daily active budgets',
      '75%, 90%, and 100% progress notifications',
      'Optional +15m Extra allowance for today',
      'Automatic daily resets aligned to your local date',
    ],
  },
  {
    id: 'website-tracking',
    title: 'Website Tracking',
    subtitle: 'Understand your browser usage.',
    badge: 'Experimental · Chrome & Edge',
    iconName: 'globe',
    bullets: [
      'Domain-level time and visit counts only (never full URLs)',
      'Automatically ignores incognito tabs and unfocused windows',
      'Custom website categories, exclusions, and daily limits',
      'Strict Focus domain blocking via unpacked MV3 extension',
    ],
  },
  {
    id: 'wellbeing-insights',
    title: 'Insights and Wellbeing',
    subtitle: 'Understand your digital habits.',
    iconName: 'sparkles',
    bullets: [
      'Transparent 0–100 Daily Wellbeing Score across 5 factors',
      'Behavioral insights from recorded desktop & browser activity',
      'Baseline-gated forecasts clearly labeled as estimates',
      'Configurable bedtime routine window and gentle reminders',
    ],
  },
  {
    id: 'analytics-exports',
    title: 'Reports and Analytics',
    subtitle: 'Make sense of your screen time.',
    iconName: 'bar-chart',
    bullets: [
      'Today, 7-Day, 30-Day, and Custom Date Range views',
      'Constructive vs. distracting usage & category breakdowns',
      'Application rankings and chronological session timelines',
      'One-click UTF-8 CSV and vector PDF report exports',
    ],
  },
  {
    id: 'break-reminders',
    title: 'Break Reminders',
    subtitle: 'Remember to take a break.',
    iconName: 'coffee',
    bullets: [
      'Active-time-only reminders that pause when you step away',
      'Built-in Eye Care, Movement, Hydration & custom intervals',
      'Quick Snooze, Complete, or Dismiss actions',
      'Full-window break overlay or subtle desktop alerts',
    ],
  },
  {
    id: 'privacy-first',
    title: 'Privacy-Focused Design',
    subtitle: 'Keep usage data on your machine.',
    iconName: 'lock',
    bullets: [
      'Local SQLite database inside your Windows user profile',
      'User-scoped Windows ACLs and DPAPI-protected IPC secret',
      'No keystroke logging, screenshots, webcam, or telemetry',
      'Export history, prune retention, or wipe records anytime',
    ],
  },
];

export interface ShowcaseScreen {
  id: string;
  tabLabel: string;
  label: string;
  title: string;
  description: string;
  image: string;
  alt: string;
  highlights: string[];
  themeBadge: string;
}

export const SHOWCASE_SCREENS: ShowcaseScreen[] = [
  {
    id: 'overview',
    tabLabel: 'Overview',
    label: 'OVERVIEW DASHBOARD',
    title: 'Every essential metric at a glance.',
    description:
      'See active vs. elapsed screen time, goal progress, constructive balance, hourly trend bars, top applications, and active focus status in one calm Obsidian workspace.',
    image: '/screenshots/overview-dark.png',
    alt: 'TYME Overview dashboard showing daily screen time, active usage card, focus summary, hourly usage trend chart, and top applications in Obsidian dark mode',
    highlights: ['Live foreground status', 'Constructive vs. other bar', 'Hourly & 7-day trend toggle'],
    themeBadge: 'Obsidian Dark',
  },
  {
    id: 'screentime',
    tabLabel: 'Analytics',
    label: 'ANALYTICS & REPORTS',
    title: 'Multi-day trends, timelines, and offline reports.',
    description:
      'Filter across Today, Last 7 Days, Last 30 Days, or any Custom Range. Inspect category proportions, longest uninterrupted sessions, and export clean CSV or PDF reports locally.',
    image: '/screenshots/screentime-dark.png',
    alt: 'TYME Analytics & Reports screen showing 7-day screen-time trend bars, category donut breakdown, constructive ratio, and Export CSV / PDF actions',
    highlights: ['Custom date range filtering', 'Category breakdown ring', 'Dependency-free CSV & PDF export'],
    themeBadge: 'Obsidian Dark',
  },
  {
    id: 'focus',
    tabLabel: 'Focus Mode',
    label: 'FOCUS MODE',
    title: 'Protect uninterrupted deep work.',
    description:
      'Run preset or custom countdown sessions with an objective, optional post-focus break, and your choice of Strict Shield window minimization or Flexible soft-block reminders.',
    image: '/screenshots/focus-dark.png',
    alt: 'TYME Focus Mode view showing circular Electric Lime focus countdown timer, Deep Work objective, preset durations, and application distraction blocklist',
    highlights: ['Strict & Flexible modes', 'Crash-safe session recovery', 'Automated focus streaks'],
    themeBadge: 'Obsidian Dark',
  },
  {
    id: 'websites',
    tabLabel: 'Websites',
    label: 'WEBSITES (EXPERIMENTAL)',
    title: 'Domain-level browser context without invasive URLs.',
    description:
      'Connect Chrome or Microsoft Edge locally over Native Messaging to measure active non-incognito domain time, assign website categories, and enforce focus or daily limits.',
    image: '/screenshots/websites-dark.png',
    alt: 'TYME Websites companion page showing domain-level time for Chrome and Edge, native bridge registration guide, category selectors, and website exclusion toggles',
    highlights: ['No paths or query strings saved', 'Incognito automatically excluded', 'One-click Native Host setup'],
    themeBadge: 'Chrome & Edge',
  },
  {
    id: 'insights',
    tabLabel: 'Insights',
    label: 'INSIGHTS & WELLBEING',
    title: 'Understand patterns—never black-box scores.',
    description:
      'Track a transparent 0–100 Digital Wellbeing Score weighted across goals, productivity balance, focus, breaks, and sleep routine consistency—with baseline-gated trend estimates.',
    image: '/screenshots/insights-light.png',
    alt: 'TYME Insights & Wellbeing view in Warm Stone Light theme displaying Digital Wellbeing Score breakdown, Smart Insights patterns, and labeled Predictive Forecasts',
    highlights: ['Transparent 5-factor score', 'Smart behavioral observations', 'Warm Stone Light theme'],
    themeBadge: 'Warm Stone Light',
  },
];

export const WEBSITE_PRIVACY_POINTS: string[] = [
  'No analytics scripts, advertising trackers, or behavior-tracking cookies are loaded by this website.',
  'All typography (Inter, Plus Jakarta Sans, and JetBrains Mono) is self-hosted in the site bundle—no external Google Fonts CDN calls are made.',
  'Your theme preference (tyme-theme) stays in your browser localStorage. Standard HTTP access logs may still be recorded by whichever static hosting provider serves the site.',
  'Outbound network requests occur only when you follow an external link (such as GitHub, release checksums, or the Portable ZIP download).',
];

export interface PrivacyControl {
  title: string;
  detail: string;
}

export const PRIVACY_CONTROLS: PrivacyControl[] = [
  {
    title: 'Local SQLite storage under your Windows profile',
    detail:
      'Usage sessions, daily summaries, focus records, and preferences are stored locally in %LocalAppData%\\MindTrack\\mindtrack.db using SQLite WAL mode with user-scoped Windows DACLs. The SQLite file is unencrypted at rest for backup portability and recovery compatibility.',
  },
  {
    title: 'DPAPI-protected IPC secret & mutual authentication',
    detail:
      'When optional browser tracking is used, the local bridge communicates over a current-user ACL Windows Named Pipe using Protocol v2 HMAC-SHA256 challenge-response authentication, replay sequence validation, client PID/path verification, and a DPAPI-protected per-user secret key.',
  },
  {
    title: 'Minimal browser extension scope',
    detail:
      'The Chrome & Edge extension requests only tabs, idle, nativeMessaging, alarms, and storage permissions—no broad host permissions. It tracks active focused domain names and visit counts only, ignoring incognito windows and omitting full URLs or page contents.',
  },
  {
    title: 'Sanitized logs, retention pruning & atomic recovery',
    detail:
      'Local logs rotate at 2 MB and redact URLs, file URIs, user directory names, UNC paths, and sensitive fields before disk write. You can configure retention pruning, clear website history separately, export CSV/PDF reports, create/restore atomic backups, or delete all usage history.',
  },
];

export interface FaqItem {
  question: string;
  answer: string;
}

export const FAQ_ITEMS: FaqItem[] = [
  {
    question: 'What is TYME?',
    answer:
      'TYME is a native Windows digital wellbeing and screen-time management desktop application built with C#, .NET 10, WPF, SQLite, and Win32 APIs. It helps you track active vs. idle computer usage, manage focus sessions, configure daily app and website limits, take regular breaks, and review your wellbeing patterns.',
  },
  {
    question: 'Is TYME free?',
    answer:
      'Yes. TYME is completely free and open source, released under the MIT License (Copyright © 2026 TYME Contributors). There are no subscriptions, user accounts, or paid tiers.',
  },
  {
    question: 'Which operating systems are supported?',
    answer:
      'TYME supports Windows 10 (version 1809 or newer) and Windows 11 on 64-bit (x64) systems. It does not support macOS, Linux, or mobile devices.',
  },
  {
    question: 'Does TYME track browser usage?',
    answer:
      'Yes, optionally—and it is currently marked as experimental. TYME includes a Chrome and Microsoft Edge Manifest V3 companion extension (MindTrack.BrowserExtension) that reports only active, focused, non-incognito domain names and durations over an authenticated local Windows Native Messaging bridge. Setting it up currently requires registering the bridge from TYME’s Websites page and loading the extension folder unpacked in Developer Mode.',
  },
  {
    question: 'Where is my usage data stored?',
    answer:
      'All data stays locally inside %LocalAppData%\\MindTrack\\ (including mindtrack.db, automated SQLite backups, recovery journals, DPAPI-protected IPC secret, and sanitized logs). Note that the folder retains the legacy internal MindTrack name so upgrades from earlier builds never lose data.',
  },
  {
    question: 'Is TYME digitally signed?',
    answer:
      'No. Version 0.1.0 is an unsigned pre-release/beta build (TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip). Windows SmartScreen may display an "Unknown Publisher" warning on first launch until a trusted code-signing certificate is provisioned for a future signed v1.0 release. SHA-256 checksums are published alongside the release so you can verify file integrity.',
  },
  {
    question: 'Can I download the source code?',
    answer:
      'Yes. The full source code, automated tests, browser extension, and installer scripts are publicly hosted on GitHub at https://github.com/dev-w-ved/MindTrack. Note that downloading source code from GitHub is for developers building locally; ordinary Windows users should download the ready-to-run Portable ZIP from Releases.',
  },
  {
    question: 'How do I install TYME?',
    answer:
      'Download TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip from the v0.1.0 release, extract the entire ZIP folder to any location on your PC (it bundles the .NET 10 runtime cleanly), and run MindTrack.exe. You will review and confirm the local tracking notice on first launch.',
  },
  {
    question: 'Does TYME work when the computer restarts?',
    answer:
      'Yes, if enabled. Inside Settings, you can toggle "Launch TYME minimized to the system tray when you sign in", which registers a standard per-user Windows startup entry (HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run). You can enable or disable this anytime, and interrupting/restarting Windows saves active sessions through a generation-based crash-recovery journal.',
  },
  {
    question: 'Can I delete my usage history?',
    answer:
      'Yes. Settings includes automatic retention pruning (30–365 day presets or indefinite, keeping custom exclusions and categories intact), a dedicated "Clear Website History" control, and a full "Delete Usage History" action that removes recorded sessions, summaries, focus logs, breaks, scores, and recovery journals (with optional checkboxes for backups and limits).',
  },
];
