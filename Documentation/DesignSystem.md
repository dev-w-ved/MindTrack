# TYME Design System (Obsidian + Electric Lime)

TYME's WPF interface implements an Obsidian monochromatic surface hierarchy with hairline `1px` borders, crisp typography, purposeful Electric Lime accents (`#C4F06A` Dark / `#4D7C0F` Light), and lightweight reduced-motion-aware transitions while preserving all MVVM bindings, tracking logic, and SQLite behavior.

> **Identity note:** **TYME** is the user-facing product name; internal WPF source paths (`MindTrack.App/...`) retain the legacy `MindTrack` namespace and project structure.

## 1. Color Tokens

Defined consistently across [DarkTheme.xaml](file:///d:/Screentime/MindTrack.App/Themes/DarkTheme.xaml) and [LightTheme.xaml](file:///d:/Screentime/MindTrack.App/Themes/LightTheme.xaml), switched via [ThemeService.cs](file:///d:/Screentime/MindTrack.App/Services/ThemeService.cs).

| Role | Resource Key | Obsidian Dark (Primary) | Warm Stone Light |
| :--- | :--- | :--- | :--- |
| Application Background | `AppBackgroundBrush` | `#101010` | `#F7F7F7` |
| Navigation Sidebar | `SidebarBackgroundBrush` | `#141414` | `#F0F0F0` |
| Primary Card Surface | `CardBackgroundBrush` | `#171717` | `#FFFFFF` |
| Secondary Card Surface | `SecondaryCardBrush` | `#202020` | `#F2F2F2` |
| Elevated Surface / Controls | `CardElevatedBrush` | `#202020` | `#EAEAEA` |
| Selected Navigation Surface | `NavSelectedBrush` | `#24261E` | `#EBF2DC` |
| Primary Hairline Border | `CardBorderBrush` | `#242424` | `#EAEAEA` |
| Secondary / Emphasized Border | `SecondaryBorderBrush` | `#303030` | `#DEDEDE` |
| Subtle Divider | `SubtleDividerBrush` | `#222222` | `#E8E8E8` |
| Primary Text | `PrimaryTextBrush` | `#F5F5F5` | `#171717` |
| Secondary Text | `SecondaryTextBrush` | `#A3A3A3` | `#666666` |
| Muted Text | `MutedTextBrush` | `#8A8A8A` | `#6E6E6E` |
| Primary Accent (Electric / Botanical Lime) | `PrimaryAccentBrush` | `#C4F06A` | `#4D7C0F` |
| Primary Button Ink | `PrimaryButtonForegroundBrush` | `#101010` | `#FFFFFF` |
| Semantic Positive | `SecondaryAccentBrush` | `#78B987` | `#2F7A47` |
| Informational / Focus Ring Fallback | `InfoAccentBrush` | `#8B9BC7` | `#4A5D8F` |
| Semantic Caution | `WarningBrush` | `#D5A45C` | `#9A6315` |
| Semantic Excessive / Danger | `DangerBrush` | `#D58B78` | `#A84432` |

## 2. Typography, Spacing & Corner Radii

Configured in [Styles.xaml](file:///d:/Screentime/MindTrack.App/Resources/Styles.xaml):
- **Type Scale**: `12` (`FontSizeCaption`), `14` (`FontSizeBody`), `16` (`FontSizeSubhead`), `20` (`FontSizeTitle`), `28` (`FontSizeHero`) using `Segoe UI Variable Text` and `Segoe UI Variable Display`.
- **Corner Radii**: `StandardCornerRadius = 12` (cards and modals), `CompactCornerRadius = 8` (buttons, inputs, sidebar items, list rows), `PillCornerRadius = 10` (status pills and badges).
- **Borders & Elevation**: Uses flat monochromatic surfaces with crisp `1px` borders (`#242424` / `#303030` Dark, `#EAEAEA` / `#DEDEDE` Light) and zero drop shadows or GPU blur effects.

## 3. Shared Styles, Reusable Controls & Motion

- **Shared Controls (`MindTrack.App/Controls/`)**:
  - [PageHeaderBar.xaml](file:///d:/Screentime/MindTrack.App/Controls/PageHeaderBar.xaml)
  - [StateFeedbackBar.xaml](file:///d:/Screentime/MindTrack.App/Controls/StateFeedbackBar.xaml)
- **Motion ([MotionBehavior.cs](file:///d:/Screentime/MindTrack.App/Behaviors/MotionBehavior.cs))**:
  - `160ms` cubic-out opacity + subtle vertical ease on explicit navigation view switches (`TargetUpdated` on `CurrentViewModel`), zero overhead during 5-second background telemetry refreshes, and automatically bypassed when Windows reduced motion (`SystemParameters.ClientAreaAnimation == false`) is enabled.

## 4. Data Visualization (LiveCharts2)

- Electric Lime (`#C4F06A` Dark / `#4D7C0F` Light) primary series and semantic category palette (`CatProductiveBrush`, `CatEducationBrush`, `CatCommunicationBrush`, `CatEntertainmentBrush`, `CatNeutralBrush`, `CatSocialBrush`, `CatGamingBrush`) across Hourly, 7-Day Weekly, Analytics Trend, Category Breakdown, and 14-Day App Detail charts.
- Minimal horizontal gridlines, no vertical separators, `AnimationsSpeed="00:00:00"` on live-bound series, and dark `#171717`/`#202020` or light `#FFFFFF` tooltips updated dynamically on theme changes.
