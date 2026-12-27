# WP10 Multi-Architecture Build Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Extend the existing WP10 build command to produce a single UWP bundle containing ARM, x86, and x64 packages while preserving the Lumia ARM deployment path.

**Architecture:** Keep the existing UWP project and PowerShell build entrypoint. Add x64 project configuration, then make the current script consistently build/package ARM, x86, and x64, validate the resulting bundle, and retain the ARM deployment compatibility artifact.

**Tech Stack:** UWP/MSBuild 15, Windows 10 SDK 10.0.15063.0, PowerShell, AppX bundle packaging.

**Spec:** `docs/superpowers/specs/2026-12-27-wp10-multi-architecture-build-design.md`

## Global Constraints

- Keep `src/ESP32AIControl.UWP/ESP32AIControl.UWP.csproj` as the only UWP application project.
- Keep the existing target SDK at `10.0.15063.0` and minimum version at `10.0.10586.0`.
- Preserve ARM packaging and the existing Lumia USB deployment helper contract.
- Build ARM, x86, and x64 from the same source revision.
- Preserve the build script's manifest-version increment and byte-for-byte restoration in `finally`.
- Do not change application UI or runtime source code.

## Review Focus

- x64 configuration must use its own output directory and not overwrite ARM/x86 intermediates.
- Bundle platform metadata and MSBuild platform selection must agree on ARM, x86, and x64.
- Version discovery must recognize the new bundle name and avoid reusing an older version.
- Failed builds must still restore the original manifest bytes.
- The legacy ARM deployment filename must contain an ARM-capable artifact, never an x64-only package.

---

### Task 1: Add x64 project configuration

**Files:**
- Modify: `src/ESP32AIControl.UWP/ESP32AIControl.UWP.csproj`

**Interfaces:**
- Consumes: Existing Debug/Release ARM and x86 property groups.
- Produces: Debug|x64 and Release|x64 configurations with x64-specific output directories.

- [x] **Step 1: Inspect project configuration and packaging properties**
  - Confirm the existing `AppxBundlePlatforms` and Debug/Release platform property groups match the design.
- [x] **Step 2: Add x64 Debug and Release property groups**
  - Mirror the corresponding x86 groups' debug/optimization/constants settings.
  - Set output paths to `bin\x64\Debug\` and `bin\x64\Release\`.
- [x] **Step 3: Extend bundle platform list**
  - Set `AppxBundlePlatforms` to include ARM, x86, and x64.
- [x] **Step 4: Validate project XML and configuration coverage**
  - Parse the project as XML.
  - Assert the bundle platform list includes all three architectures and both x64 configuration groups exist.

### Task 2: Extend the primary build script

**Files:**
- Modify: `scripts/build-wp10-debug.ps1`

**Interfaces:**
- Consumes: The project configurations from Task 1.
- Produces: One primary ARM+x86+x64 debug bundle and the existing ARM-compatible deployment artifact.

- [x] **Step 1: Update package version discovery**
  - Recognize prior ARM+x86+x64 bundle filenames in `BuildOutput`.
  - Continue recognizing existing ARM+x86 bundles and package directories so version numbers never move backwards.
- [x] **Step 2: Update build invocation and output selection**
  - Invoke MSBuild separately with `Platform` and `PlatformTarget` set to ARM, x86, and x64.
  - Disable per-build bundling, collect the three independently compiled APPX files, then create one bundle with MakeAppx.
  - Do not use `RuntimeIdentifiers` as a substitute for compiling each architecture.
- [x] **Step 3: Validate bundle output**
  - Inspect each APPX executable's PE machine value before bundling (ARM `0x01C4`, x86 `0x014C`, x64 `0x8664`).
  - Inspect the resulting bundle manifest and re-check the PE machine in each embedded APPX.
  - Fail before publishing output if any architecture label and executable machine disagree.
- [x] **Step 4: Preserve Lumia deployment compatibility**
  - Keep the existing stable ARM deployment filename contract.
  - Ensure that compatibility artifact is sourced from a package/bundle that actually contains ARM.
- [x] **Step 5: Preserve signing and cleanup behavior**
  - Keep optional certificate signing behavior.
  - Keep manifest restoration in `finally`, including on MSBuild or packaging failures.
- [x] **Step 6: Static-check the script**
  - Parse/check PowerShell syntax where available.
  - Verify version matching handles both old and new bundle naming patterns.

### Task 3: Validate architecture packaging and regression safety

**Files:**
- No new application source files.
- Validation targets: project file, main build script, generated AppPackages and BuildOutput artifacts.

- [x] **Step 1: Run static configuration checks**
  - Confirm ARM, x86, x64 are present in project packaging metadata.
  - Confirm all three platform output directories are distinct.
- [ ] **Step 2: Run the primary build script on a Windows machine with VS2017/MSBuild and the required Windows SDK**
  - Command: `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/build-wp10-debug.ps1`
  - Expected: successful ARM+x86+x64 bundle output.
- [ ] **Step 3: Inspect bundle architecture contents**
  - Confirm the generated bundle contains ARM, x86, and x64 application packages.
- [x] **Step 4: Verify ARM deployment artifact**
  - Confirm the stable deployment filename resolves to an ARM-capable package and the existing Lumia USB deployment helper still selects it.
- [ ] **Step 5: Verify failure cleanup**
  - Force or simulate an MSBuild failure in a controlled local test and compare the manifest bytes before and after; they must match.
- [x] **Step 6: Record verification limits**
  - If the available environment cannot run Windows MSBuild or install the package, report that explicitly; do not claim a successful build or device installation.


## Execution status

The first multi-architecture attempt was tested on a Windows 10 x64 PC and exposed a packaging defect: the bundle manifest labelled an APPX as x64 while its executable PE machine was ARM (`0x01C4`). Windows reported activation event 5961 / HRESULT `0x800700D8` (machine type mismatch).

Corrective implementation committed to `feature/windows10-mobile-android-ui-port`:
- Each Debug/Release project configuration now explicitly sets `PlatformTarget` to its matching architecture.
- The primary build script no longer relies on one ARM MSBuild invocation plus `RuntimeIdentifiers`.
- It runs three independent MSBuild package builds (ARM, x86, x64), disables per-build bundle creation, and collects the resulting APPX files.
- It validates the PE machine in each APPX before bundling, creates the combined APPXBUNDLE with MakeAppx, and validates both the bundle architecture metadata and the embedded executable machine values before publishing.
- Manifest version restoration remains byte-for-byte in a `finally` block. Lumia compatibility filenames are retained and point to the verified bundle containing ARM.

Static review confirmed all six project configurations have matching `PlatformTarget` values and the script contains no RuntimeIdentifiers-based pseudo-multiplatform build. This environment cannot execute Windows PowerShell, VS2017 MSBuild, MakeAppx, or install packages. The new script therefore still requires a real Windows build run and PE inspection results before the implementation can be considered validated. Do not mark PC or Lumia installation acceptance complete until tested on both devices.
