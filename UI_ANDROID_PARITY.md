# Visual parity plan — Android functionality, Windows 10 Mobile presentation

Target branch: feature/windows10-mobile-android-ui-port.
Target application: src/ESP32AIControl.UWP.
Reference device: Lumia 830, 720 × 1280.

## Non-negotiable visual direction

This is a Windows 10 Mobile interface, not a Material/Android reskin and not Windows Phone 8.1:
- Black/dark Windows system surfaces.
- Segoe UI and Segoe MDL2 Assets glyphs.
- Windows blue accent.
- Flat buttons and controls, square geometry, thin separators.
- Large Windows-style page titles and hamburger navigation.
- Pivot-like horizontal page switching and compact command/navigation controls.

## Functional parity

Android remains the reference for MQTT and widget behavior only. The Windows 10 Mobile client must preserve:
- MQTT connection and ESP32 configuration parsing.
- Dynamic device pages and widget ordering.
- Toggle, button, range, input, progress, chart and read-only values.
- History, graphs, export, scheduling, scenarios, voice and diagnostics.

## Visual implementation

- App-wide palette and common control styles: src/ESP32AIControl.UWP/App.xaml.
- Main navigation and application shell: src/ESP32AIControl.UWP/MainPage.xaml.
- Dynamically rendered device widgets: src/ESP32AIControl.UWP/DashboardRenderer.cs.
- Programmatically constructed secondary screens: src/ESP32AIControl.UWP/MainPage.xaml.cs.

## Verification

Visual work is not complete until every primary screen has been reviewed at the Lumia 830 resolution. No build or deployment is implied by these source edits.
