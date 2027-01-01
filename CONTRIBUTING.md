# Contributing to TYME

Thank you for helping improve **TYME** (internally maintained under the repository name `MindTrack`)!

## Architecture Overview
- `MindTrack.Core`: Domain models, interfaces, and pure formatting/categorization services.
- `MindTrack.Data`: SQLite database initialization, migrations (`DatabaseMigrator`), and repositories (`Microsoft.Data.Sqlite`).
- `MindTrack.Tracking`: Win32 foreground hooks (`Win32EventHost`), `GetLastInputInfo` idle detection, Focus Shield (`Win32WindowBlocker`), Wellbeing Monitor, and Browser Bridge.
- `MindTrack.Intelligence`: Multi-day analytics, CSV/PDF report exporters, Digital Wellbeing Score, Smart Insights, Predictive Analytics, and Gamification.
- `MindTrack.NativeHost`: Native Messaging stdio bridge for Chrome/Edge extensions.
- `MindTrack.App`: WPF XAML desktop UI (MVVM, Dark & Light themes, LiveCharts2, Win32 system tray).
- `MindTrack.BrowserExtension`: Manifest V3 extension for Chrome and Edge.
- `MindTrack.Tests`: xUnit unit and integration test suite.

## Community & Discussions
- **Participate in Discussions:** Join conversations, share impressions, vote in polls, or ask setup questions in [GitHub Discussions](https://github.com/dev-w-ved/MindTrack/discussions).
- **Report Bugs:** Search existing threads first, discuss troubleshooting or unconfirmed behavior under **Bug Reports** in Discussions, and submit confirmed reproducible defects with environment details and sanitized steps at [GitHub Issues](https://github.com/dev-w-ved/MindTrack/issues). Never upload personal SQLite database files (`mindtrack.db`) or unredacted personal logs.
- **Suggest Features:** Share ideas, motivation, and workflow details in **Feature Requests** on [GitHub Discussions](https://github.com/dev-w-ved/MindTrack/discussions).
- **Respectful Communication:** All participants are expected to keep feedback constructive and follow our [Code of Conduct](.github/CODE_OF_CONDUCT.md).

## Build & Test
```powershell
dotnet restore MindTrack.sln
dotnet build MindTrack.sln -c Release
dotnet test MindTrack.Tests\MindTrack.Tests.csproj -c Release
```

## Guidelines
- Keep all data storage strictly local-first and privacy-respecting.
- Never fabricate usage statistics, insights, or predictions when historical data is missing.
- Ensure all new logic has unit/integration coverage in `MindTrack.Tests`.
