# TYME — Milestone 5 Documentation

> **Historical Development Record:** This document preserves internal engineering notes from Milestone 5 during initial development and is not primary end-user documentation. For current overview, installation, and usage, see the main [README](../../README.md).

> **Identity note:** **TYME** is the product name; internal `MindTrack.*` assemblies and storage identifiers are preserved for upgrade compatibility.

## Overview

Milestone 5 delivers the **Intelligent Insights Engine**, **Predictive Analytics**, **Digital Wellbeing Score (0–100)**, **Sleep & Digital Routines**, and **Optional Gamification** (achievements, weekly challenge, and streaks).

## Implemented Capabilities

- **Database Schema (`Migration 004_Milestone5InsightsWellbeingRoutines`)**:
  - Added `DailyWellbeingScores` and seeded `Achievements` in [DatabaseMigrator.cs](../../MindTrack.Data/Migrations/DatabaseMigrator.cs) and [SqliteWellbeingRepository.cs](../../MindTrack.Data/Repositories/SqliteWellbeingRepository.cs).
  - Extended [UserSettings.cs](../../MindTrack.Core/Models/UserSettings.cs) and [SqliteSettingsRepository.cs](../../MindTrack.Data/Repositories/SqliteSettingsRepository.cs) with bedtime/wake-up schedule, bedtime notification toggle, and gamification enable toggle.
- **Digital Wellbeing Score (`WellbeingScoreCalculator`)**:
  - Transparent 0–100 daily habit score across Goal Adherence (25), Productive Balance (25), Focus Sessions (20), Break Consistency (15), and Routine Balance (15) with day-over-day explanations in [WellbeingScoreCalculator.cs](../../MindTrack.Intelligence/WellbeingScore/WellbeingScoreCalculator.cs).
- **Predictive Analytics & Smart Insights**:
  - [PredictiveAnalyticsService.cs](../../MindTrack.Intelligence/Predictions/PredictiveAnalyticsService.cs) checks for a minimum 3-day recorded baseline before computing expected daily/weekly screen time, goal exceed probability, and trend direction—labeling predictions explicitly as estimates.
  - [InsightsHubOrchestrator.cs](../../MindTrack.Intelligence/Analytics/InsightsHubOrchestrator.cs) aggregates real top apps, top websites, app-switching frequency, peak activity window, focus consistency, and late-night routine trends.
- **Sleep & Digital Routines**:
  - Configurable bedtime and wake-up window with non-intrusive bedtime reminders in [WellbeingMonitorService.cs](../../MindTrack.Tracking/SessionManager/WellbeingMonitorService.cs) (never shuts down the PC).
- **Optional Gamification & Insights Hub UI**:
  - [GamificationService.cs](../../MindTrack.Intelligence/WellbeingScore/GamificationService.cs) evaluates real milestone achievements and weekly challenges from SQLite history.
  - Built [InsightsViewModel.cs](../../MindTrack.App/ViewModels/InsightsViewModel.cs) and [InsightsView.xaml](../../MindTrack.App/Views/InsightsView.xaml) featuring the Wellbeing Score card, 30-day LiveCharts2 score trend, Smart Insights, Predictive Forecasts, Sleep Routine controls, and toggleable Milestones.
