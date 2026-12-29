# TYME Design System (Minimalist Dark Bento)

TYME's WPF interface implements a predominantly monochromatic black and charcoal Bento aesthetic with thin `1px` borders, crisp typography, restrained electric blue accents, and lightweight reduced-motion-aware transitions while preserving all MVVM bindings, tracking logic, and SQLite behavior.

> **Identity note:** **TYME** is the user-facing product name; internal WPF source paths (`MindTrack.App/...`) retain the legacy `MindTrack` namespace and project structure.

## 1. Color Tokens

Defined identically across [DarkTheme.xaml](file:///d:/Screentime/MindTrack.App/Themes/DarkTheme.xaml) and [LightTheme.xaml](file:///d:/Screentime/MindTrack.App/Themes/LightTheme.xaml), switched via [ThemeService.cs](file:///d:/Screentime/MindTrack.App/Services/ThemeService.cs).

| Role | Resource Key | Dark Bento (Primary) | Light Mode |
| :--- | :--- | :--- | :--- |
| Application Background | `AppBackgroundBrush` | `#0A0A0B` | `#F7F7F8` |
| Navigation Sidebar | `SidebarBackgroundBrush` | `#101011` | `#FFFFFF` |
| Primary Card Surface | `CardBackgroundBrush` | `#161617` | `#FFFFFF` |
| Secondary Card Surface | `SecondaryCardBrush` | `#1C1C1E` | `#F2F2F5` |
| Elevated Surface / Controls | `CardElevatedBrush` | `#222225` | `#EBEBF0` |
| Primary Hairline Border | `CardBorderBrush` | `#29292D` | `#E2E2E7` |
| Secondary / Emphasized Border | `SecondaryBorderBrush` | `#343438` | `#CECED6` |
| Subtle Divider | `SubtleDividerBrush` | `#222226` | `#E6E6EB` |
| Primary Text | `PrimaryTextBrush` | `#F5F5F5` | `#111113` |
| Secondary Text | `SecondaryTextBrush` | `#A1A1A6` | `#52525B` |
| Muted Text | `MutedTextBrush` | `#74747B` | `#6E6E77` |
| Primary Accent (Electric Blue) | `PrimaryAccentBrush` | `#6488F5` | `#3B63E6` |
| Primary Button Ink | `PrimaryButtonForegroundBrush` | `#0A0A0B` | `#FFFFFF` |
| Semantic Positive / Active | `SecondaryAccentBrush` | `#34D399` | `#15803D` |
| Semantic Caution | `WarningBrush` | `#F59E0B` | `#B45309` |
| Semantic Excessive / Danger | `DangerBrush` | `#EF4444` | `#DC2626` |

## 2. Typography, Spacing & Corner Radii

Configured in [Styles.xaml](file:///d:/Screentime/MindTrack.App/Resources/Styles.xaml):
- **Type Scale**: `12` (`FontSizeCaption`), `14` (`FontSizeBody`), `16` (`FontSizeSubhead`), `20` (`FontSizeTitle`), `28` (`FontSizeHero`) using `Segoe UI Variable Text` and `Segoe UI Variable Display`.
- **Corner Radii**: `StandardCornerRadius = 12` (Bento cards and modals), `CompactCornerRadius = 8` (buttons, inputs, sidebar items, list rows), `PillCornerRadius = 10` (status pills and badges).
- **Borders & Elevation**: Uses flat monochromatic surfaces with crisp `1px` borders (`#29292D` / `#343438`) and zero drop shadows or GPU blur effects.

## 3. Shared Styles, Reusable Controls & Motion

- **Shared Controls (`MindTrack.App/Controls/`)**:
  - [PageHeaderBar.xaml](file:///d:/Screentime/MindTrack.App/Controls/PageHeaderBar.xaml)
  - [StateFeedbackBar.xaml](file:///d:/Screentime/MindTrack.App/Controls/StateFeedbackBar.xaml)
- **Motion ([MotionBehavior.cs](file:///d:/Screentime/MindTrack.App/Behaviors/MotionBehavior.cs))**:
  - `160ms` cubic-out opacity + subtle vertical ease on explicit navigation view switches (`TargetUpdated` on `CurrentViewModel`), zero overhead during 5-second background telemetry refreshes, and automatically bypassed when Windows reduced motion (`SystemParameters.ClientAreaAnimation == false`) is enabled.

## 4. Data Visualization (LiveCharts2)

- Monochromatic electric blue (`#6488F5`) rounded column bars (`Rx = 4, Ry = 4`) across Hourly, 7-Day Weekly, Analytics Trend, and 14-Day App Detail charts.
- Minimal horizontal gridlines (`#222226` Dark / `#E6E6EB` Light), no vertical separators, `AnimationsSpeed="00:00:00"` on live-bound series, and dark `#1C1C1E` / light `#FFFFFF` tooltips updated on theme changes.
