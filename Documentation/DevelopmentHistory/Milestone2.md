# TYME — Milestone 2 Documentation

> **Historical Development Record:** This document preserves internal engineering notes from Milestone 2 during initial development and is not primary end-user documentation. For current overview, installation, and usage, see the main [README](../../README.md).

## Overview

Milestone 2 expands TYME (internally structured under legacy `MindTrack.*` projects/namespaces) with full application usage management (30-day history, daily averages, launch counts, and per-app charts) and a multi-day Analytics & Reports hub featuring date presets, custom date ranges, trend and category charts, and dependency-free CSV & PDF export.

## Implemented Capabilities

- **Analytics Core & Queries (`MindTrack.Core`, `MindTrack.Data`, `MindTrack.Intelligence`)**:
  - `AnalyticsReport`, `DailyTrendPoint`, `CategoryUsageBreakdown`, `AppAnalyticsSummary`, and `ApplicationHistorySnapshot` in [AnalyticsModels.cs](../../MindTrack.Core/Models/AnalyticsModels.cs).
  - `GetApplicationDailyHistoryAsync` and `GetFocusSummaryRangeAsync` in [SqliteUsageRepository.cs](../../MindTrack.Data/Repositories/SqliteUsageRepository.cs).
  - `UsageAnalyticsService` in [UsageAnalyticsService.cs](../../MindTrack.Intelligence/Analytics/UsageAnalyticsService.cs) computing continuous daily trends, productive vs. unproductive ratios, category shares, and 30-day per-application history.
- **CSV & PDF Export (`MindTrack.Intelligence`)**:
  - `ReportExporter` in [ReportExporter.cs](../../MindTrack.Intelligence/Analytics/ReportExporter.cs) generating UTF-8 CSV reports and multi-page vector PDF 1.4 documents (`SimplePdfReportWriter`) with zero external PDF library dependencies.
- **Application Management (`ApplicationsView` / `ApplicationsViewModel`)**:
  - Search with placeholder watermark, category filter, and sorting (`Today`, `7 Days`, `30 Days`, `Name`).
  - Expanded detail panel with Today, 7-Day, 30-Day totals, Daily Average, 30-Day Launches, Longest Session, 14-day LiveCharts2 usage history chart, category editor, exclusion toggle, and executable path.
- **Analytics & Reports Hub (`ScreenTimeView` / `ScreenTimeViewModel`)**:
  - Date range selector (`Today`, `Last 7 Days`, `Last 30 Days`, `Custom Range` with `From` / `To` pickers).
  - LiveCharts2 Screen-Time Trend column chart (hourly for 1 day, daily for multi-day ranges) and Category Breakdown doughnut chart.
  - Productive vs. Unproductive summary strip and Focus Statistics integration.
  - Sub-tab toggle between ranked Application Usage and chronological Session Timeline, plus one-click `Export CSV` and `Export PDF` actions.
- **Startup Safety**:
  - Explicit startup error dialog and clean exit in [App.xaml.cs](../../MindTrack.App/App.xaml.cs) if database initialization fails.
