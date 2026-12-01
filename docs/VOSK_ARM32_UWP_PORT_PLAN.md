# Vosk ARM32 for Windows 10 Mobile UWP — preparation plan

Status: research/preparation only. No production voice path is changed by this branch.

## Target

- Device: Lumia 830, ARM32 (ARMv7-class CPU).
- OS: Windows 10 Mobile 10.0.14393.2551.
- App: `src/ESP32AIControl.UWP`, UWP, minimum SDK 10.0.10586.0, target SDK 10.0.15063.0.
- Language: Russian offline recognition.
- Existing Marfa command engine, confirmation flow, TTS, MQTT and scenario logic must remain intact.

## Findings from upstream support/build material

1. Vosk's published installation matrix lists Windows x86 and x64, Linux ARM64 and Raspberry Pi, but does not list Windows ARM32. Therefore there is no supported ready-made Windows ARM32 binary to drop into this app.
   - https://alphacephei.com/vosk/install
2. Upstream Vosk CI has a Windows 32-bit MinGW build script (i686), but that produces x86, not ARM32. It cannot run natively on Lumia's ARM processor.
   - https://github.com/alphacep/vosk-api/blob/master/travis/build-wheels-win32.sh
3. Upstream cross-build scripts recognise Linux armv7 targets, but that output is an ELF `.so`, not a Windows ARM DLL.
   - https://github.com/alphacep/vosk-api/blob/master/travis/build-wheels-dockcross.sh
4. UWP native code has stricter runtime/API requirements. A desktop Win32 DLL cannot be assumed to load in UWP unchanged; native code and dependencies must be built and validated for the UWP app model.
   - https://learn.microsoft.com/en-us/cpp/porting/how-to-use-existing-cpp-code-in-a-universal-windows-platform-app
   - https://learn.microsoft.com/en-us/cpp/c-runtime-library/windows-store-apps-the-windows-runtime-and-the-c-run-time

## Technical decision

Do not use the published Linux ARMv7 `.so` or Windows x86 `.dll` in the phone app. Neither matches the target ABI/platform.

The viable experiment is a native **MSVC ARM32 UWP** build of the Vosk C API and its complete dependency chain, or a carefully isolated port of the required Kaldi/Vosk subset to that toolchain. MinGW ARM Windows output is not accepted unless it is proven to load and pass UWP deployment/runtime checks on Windows 10 Mobile.

The largest uncertainty is not the C API wrapper: it is whether the Kaldi/Vosk dependency chain (Kaldi, OpenFST, math/BLAS layer, threading and runtime dependencies) can be built for MSVC ARM32 under the Windows 10 Mobile UWP API contract without unsupported POSIX/desktop calls.

## Staged implementation

### Stage 0 — toolchain and source audit (no app changes)
- Confirm Visual Studio 2017 C++ ARM/UWP toolchain and Windows 10 SDK components installed on the build PC.
- Pin Vosk and its matching Kaldi fork to exact commits/tags.
- Inventory third-party dependencies and platform-specific source files.
- Produce a dependency/build matrix: ARM32 compiler support, UWP API compatibility, CRT linkage, threading, math backend.
- Stop here if a required dependency has no plausible ARM32/UWP path; report the exact blocker rather than creating a fake DLL.

### Stage 1 — minimal native ABI proof
- Build a tiny ARM32 UWP native component/DLL with the same toolset and package settings as the app.
- Export a tiny C ABI function and call it from a test-only C# page.
- Verify architecture with PE inspection and load/call/unload on the Lumia.
- This isolates packaging/PInvoke/ABI issues before introducing Kaldi.

### Stage 2 — Vosk dependency proof
- Build the smallest dependency subset needed by Vosk's C API for ARM32 UWP.
- Keep the C API narrow: model create/free, recognizer create/free, accept PCM, partial/final result, reset.
- Avoid Python, MinGW runtime DLLs, desktop process APIs and unsupported CRT features.
- Record every dependency and its license.

### Stage 3 — offline Russian recognition proof
- Package/extract the small Russian model under app-local storage.
- Feed recorded PCM first (no microphone) to prove model loading and Russian decoding.
- Measure load time, peak memory, CPU time and binary/package size on the phone.
- Then test live microphone capture using UWP audio APIs and explicit cleanup on suspend/resume.

### Stage 4 — Marfa adapter (only after stages 1–3 pass)
- Introduce an internal recognition-engine interface and a Vosk implementation.
- Keep the current system recognizer as a fallback during development.
- Route recognized text into the existing Marfa command engine; do not duplicate command parsing, confirmations, TTS, scenario handling or MQTT actions.
- Preserve existing wake/follow-up, cancellation, lifecycle and confirmation behavior.
- Add a setting/feature switch so Vosk can be disabled without affecting the rest of the app.


## Existing Marfa integration points inspected

The current UWP branch already has a clear separation between speech recognition callbacks and command interpretation:

- `MainPage.xaml.cs` owns the current Windows `SpeechRecognizer` instance and its microphone/session lifecycle.
- `StartMarfaContinuousAsync` creates a `SpeechRecognizer(new Language("ru-RU"))`, compiles dictation constraints, and handles `ResultGenerated`.
- The result callback dispatches recognized text to `HandleMarfaRecognizedTextAsync`.
- `HandleMarfaRecognizedTextAsync` routes text into the existing Marfa command/confirmation pipeline.
- `MarfaCommandEngine` and the scenario stores are separate core classes and should not be coupled to Vosk.
- The manual one-shot command path and continuous path currently share Windows speech APIs; a Vosk adapter must support both modes or intentionally route one-shot PCM through the same streaming recognizer.
- The app manifest already declares `DeviceCapability Name="microphone"`.

Integration rule: replace only the speech input implementation behind a narrow adapter. Do not rewrite `HandleMarfaRecognizedTextAsync`, the command engine, confirmation handling, speech synthesis, MQTT or scenario execution. The existing wake-word logic currently operates on text returned by continuous dictation; Vosk integration must preserve the timing/cancellation semantics and must not silently change the wake/follow-up state machine.

## Acceptance gates

- [ ] Native binary is PE ARM (not x86, ARM64, ELF or desktop-only).
- [ ] DLL/component loads and executes on Windows 10 Mobile 14393.2551.
- [ ] All native dependencies resolve from the app package or supported OS components.
- [ ] No unsupported UWP API/CRT calls; package passes deployment/validation.
- [ ] Russian model loads offline with network disabled.
- [ ] Recorded PCM test returns Russian text.
- [ ] Live microphone test works after screen-off/suspend/resume within OS background limits.
- [ ] Memory/CPU/load-time measurements are acceptable on Lumia 830.
- [ ] Marfa command/confirmation regression tests pass.
- [ ] Existing speech/TTS and app behavior remain available when Vosk is disabled.

## Current conclusion

This is technically possible only as an unsupported porting experiment; upstream does not provide a ready Windows ARM32 Vosk package. The critical feasibility gate is a native MSVC ARM32 UWP build of Kaldi and its math/threading dependencies. Do not promise success until that gate is demonstrated on the target device.
