# Windows 10 Multi-Architecture Build Design

## Intent
Extend the existing Windows 10 build so one invocation packages the shared application for Windows 10 Mobile and ordinary Windows PCs. All product changes remain in the same UWP project and source tree.

## Goals
- Keep the existing ARM build/install path working for Windows 10 Mobile.
- Add x64 for 64-bit Windows PCs and retain x86 where supported.
- Build the architectures from the same project and source revision.
- Keep package versioning and output handling deterministic.
- Preserve the existing USB deployment helper's expected ARM package compatibility.

## Non-goals
- No second UWP project, forked source tree, or separate PC-only implementation.
- No changes to application UI or runtime behavior as part of this build-system change.
- Do not claim PC compatibility for dependencies or APIs until the x64 build validates them.

## Constraints
- Project: `src/ESP32AIControl.UWP/ESP32AIControl.UWP.csproj`.
- Main build entrypoint: `scripts/build-wp10-debug.ps1`.
- Current target platform baseline: Windows 10 SDK 10.0.15063.0; minimum 10.0.10586.0.
- Current package bundle platforms: ARM and x86.
- Existing ARM deployment flow must not regress.

## Approaches
1. Extend the existing UWP project and main build script (chosen): add the x64 platform configuration and include x64 in bundle packaging/version discovery/output checks. This keeps one source of truth and one normal build command.
2. Create a separate PC project or build script: rejected because it duplicates build entrypoints and risks divergence between mobile and PC builds.

## Design
- Set an explicit matching `PlatformTarget` in every ARM, x86, and x64 Debug/Release configuration, with architecture-specific output directories.
- Keep the package bundle architecture list at ARM, x86, and x64.
- Update the existing main PowerShell build script to invoke MSBuild independently for ARM, x86, and x64 with matching `Platform` and `PlatformTarget`, create a single bundle from the three APPX files with MakeAppx, and retain deterministic version discovery/output handling.
- Validate the executable PE machine type inside every APPX and again inside the final bundle; fail before publishing if the architecture metadata and binary disagree.
- Keep the existing ARM-compatible deployment artifact/filename available for the current USB deployment workflow; do not silently redirect Lumia deployment to an x64-only package.
- Keep manifest version increment and byte-for-byte restoration behavior.
- Validate the produced bundle's architecture contents and PE machine types. If a dependency or API prevents an architecture build, report the exact blocker rather than removing an architecture or weakening the mobile build.

## Acceptance
- One invocation of `scripts/build-wp10-debug.ps1` produces a bundle containing ARM, x86, and x64 packages.
- The ARM package remains installable through the existing Lumia deployment flow.
- The x64 package is available for installation on a compatible Windows 10 PC.
- Manifest version restoration still occurs even when a build fails.
- No application source/UI behavior changes are included.
