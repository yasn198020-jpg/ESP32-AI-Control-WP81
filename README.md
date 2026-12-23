# ESP32-AI-Control — Windows 10 Mobile

Native UWP client for Windows 10 Mobile, targeting Lumia-class ARM devices (including Lumia 830).

## Visual direction

The interface follows the Windows 10 Mobile system language rather than Android or Windows Phone 8.1:
- Dark system theme with black page background and charcoal surfaces.
- Segoe UI typography and Segoe MDL2 Assets icon glyphs.
- Windows blue accent, flat controls, square edges and thin separators.
- Large page titles, hamburger navigation, pivot-like page selection and a compact bottom command/navigation bar.
- Responsive UWP XAML layout for Windows 10 Mobile screen sizes.

## Application architecture

- UWP / WinRT XAML application.
- ESP32 MQTT protocol remains unchanged.
- MQTT transport, protocol parsing, state, history, graphs, scheduling, voice and export remain separate from presentation.
- Android is used only as the functional reference for device/widget behavior; its Material styling is not copied.

## Included functionality

- Native MQTT 3.1.1 transport over StreamSocket, HELLO handshake and topic subscription.
- ESP32 status, event and configuration parsing.
- Dynamic device pages and controls from MQTT configuration.
- Toggle, action button, range, input, progress and chart widget rendering.
- Local measurement history, graphs and export.
- Delayed commands, scenarios and Marfa voice interaction.
- Application settings, diagnostics and update flow.

## Target

The UWP project is src/ESP32AIControl.UWP. Its project configuration targets Windows 10 SDK 10.0.15063 with minimum 10.0.10586 and ARM packaging for Windows 10 Mobile.

Build and device-side verification are intentionally separate from UI editing. Do not treat visual changes as device-verified until checked on a Lumia target.
