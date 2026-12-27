# Build Folder Guide

Use these as the main entrypoints:

- `Build-Project.ps1`
  - small public NuGet front door, matching the OfficeIMO build shape
  - invokes `Invoke-ProjectBuild` with `project.build.json`
  - builds and publishes `IntelligenceX` before `IntelligenceX.Storage.SQLite`
- `Build-Product.ps1`
  - app, tray, installer, tool, and coordinated product-release path
  - thin wrapper over `powerforge release`
  - workspace preflight is now declared in `release.json` + `workspace.validation.json`, not hard-coded in the script
- `Build-Release.ps1`
  - repo-level release wrapper when you want workspace validation + package assets + portable chat bundle + MSI
  - now a thin compatibility wrapper over `Build-Product.ps1`
  - `Frontend app` stays on the unified `Build-Product.ps1` / PowerForge path and maps release intent to package / portable / installer outputs
  - defaults to a release-facing `Artifacts\UploadReady\<release-id>` root with `NuGet`, `GitHub`, `Winget`, and metadata outputs
  - can also publish the staged release automatically:
    - `-PublishGitHub` forwards to `powerforge release --publish-project-github`, which uses the top-level `GitHub` section in `Build\release.json` to create or reuse the unified repo `v<version>` release and upload the staged assets
    - `-PublishNuget` forwards to `powerforge release --publish-nuget`, which pushes staged `.nupkg` files to the configured NuGet feed
    - `-Publish` enables both
  - `Frontend host` is no longer silently rerouted through a fallback path; use the advanced helpers directly until the unified config models that release flow
- `Test-LedgerUpgrade.py`
  - run `python Build/Test-LedgerUpgrade.py <previous-dll> <candidate-dll> <new-scratch-child>` with both builds and their runtime files available
  - exercises loopback-only service restarts with five simulated hosts and a retained request. Use a previous build with provider blocker support. The candidate must support ask recovery and the doctor command. Dispose of the isolated state with the scratch directory.
- `Publish-LedgerAgent.ps1`
  - one platform kit for the Ledger reporter and service with the agent service, its MCP server and the native inbox hook
  - setup steps: `InternalDocs/ledger-agent-setup.md`
- `Build-Workspace.ps1`
  - thin compatibility wrapper over `powerforge workspace validate`
- `workspace.validation.json`
  - declarative workspace-validation contract used by `Build-Workspace.ps1`
  - also consumed by `Build-Product.ps1` through unified `powerforge release`
- `powerforge.plugins.json`
  - declarative plugin catalog used by `Internal\Export-PluginFolders.ps1` and `Advanced\Publish-Plugins.ps1`
- `release.json`
  - now declares the release-facing `UploadReady` layout, unified repo GitHub release publishing, and default Winget manifest generation for Tray + Chat
- `release.packages.json`
  - retained release-graph package configuration for explicit/custom release orchestration
- `project.build.json`
  - focused public NuGet package build used by `Build-Project.ps1`
  - owns matching `0.1.x` versions and dependency order for `IntelligenceX` and `IntelligenceX.Storage.SQLite`
- `Test-Packages.ps1`
  - validates the actual `.nupkg` payload, portable symbols, framework assemblies, XML documentation, icon, README files, and package dependency boundary
  - restores and runs `IntelligenceX.PackageSmoke` from the local package directory to prove a clean consumer can use the core SDK on .NET Framework 4.7.2, .NET 8, and .NET 10, plus SQLite on both supported modern package surfaces
- `release.reviewer.json`
  - reviewer-only PowerForge release config used by `release-reviewer.yml`
  - publishes stable multi-RID reviewer assets to the `reviewer-latest` release tag when `-PublishToolGitHub` is used
- `Run-Project.ps1`
  - unified local runtime entrypoint for `Chat.Host`, `Chat.App`, `Chat.Service`, `Tray`, and `Cli`
  - prints the resolved PowerForge command so it is easier to see what will actually run
- `run.profiles.json`
  - declarative local run targets used by `Run-Project.ps1`
- `Release-Matrix.md`
  - short command/style matrix for publish and release choices

Folder layout:

- `Build\`
  - front-door commands and release configs only
- `Build\Advanced\`
  - fallback/manual release helpers
- `Build\Internal\`
  - implementation helpers that other scripts call
- `Build\Chat\`
  - specialized chat runtime, scenario, and QA harness scripts

Examples:

```powershell
./Build/Build-Project.ps1 -Plan $true
./Build/Build-Project.ps1 -Build $true
pwsh ./Build/Test-Packages.ps1 -PackageDirectory ./Artifacts/ProjectBuild/packages
./Build/Build-Project.ps1 -PublishNuget $true
pwsh ./Build/Build-Product.ps1 -Plan
powerforge workspace validate --config ./Build/workspace.validation.json --list
powerforge workspace validate --config ./Build/workspace.validation.json --profile oss --enable-feature chat
pwsh ./Build/Build-Product.ps1 -SkipWorkspaceBuild -ToolsOnly -Targets IntelligenceX.Tray
pwsh ./Build/Build-Product.ps1 -Configuration Debug -ToolsOnly -Targets IntelligenceX.Chat.App -Styles PortableCompat
pwsh ./Build/Build-Product.ps1 -ToolsOnly -Targets IntelligenceX.Chat.App -Styles PortableCompat -IncludeSymbols
pwsh ./Build/Build-Product.ps1 -ToolsOnly -Targets IntelligenceX.Chat.App -Styles PortableCompat -SignInstaller
pwsh ./Build/Build-Product.ps1 -ToolsOnly -Targets IntelligenceX.Chat.App -Styles PortableCompat -SignInstaller -SignThumbprint <thumbprint>
pwsh ./Build/Build-Product.ps1 -ToolsOnly -Targets IntelligenceX.Chat.App -Styles PortableCompat -SignInstaller -SignSubjectName "Evotec Code Signing" -SignOnFailure Warn
pwsh ./Build/Build-Product.ps1 -ToolsOnly -Targets IntelligenceX.Chat.App -Styles PortableCompat
pwsh ./Build/Build-Product.ps1 -ToolsOnly -Targets IntelligenceX.Chat.App -Styles PortableCompat -ToolOutputs Portable,Installer
pwsh ./Build/Build-Product.ps1 -StageRoot ./Artifacts/Releases/demo -SkipChecksums
pwsh ./Build/Advanced/Build-Reviewer.ps1
pwsh ./Build/Advanced/Build-Reviewer.ps1 -PublishGitHub
pwsh ./Build/Build-Release.ps1 -Runtime win-x64 -Configuration Release
pwsh ./Build/Build-Release.ps1 -Runtime win-x64 -Configuration Release -OutDir ./Artifacts/UploadReady/manual-smoke
pwsh ./Build/Build-Release.ps1 -Runtime win-x64 -Configuration Release -SignInstaller -Publish
pwsh ./Build/Run-Project.ps1 -ListTargets
pwsh ./Build/Run-Project.ps1 -Target Chat.App
pwsh ./Build/Run-Project.ps1 -Target Chat.Host -AllowRoot C:\Support\GitHub
pwsh ./Build/Run-Project.ps1 -Target Tray
pwsh ./Build/Run-Project.ps1 -Target Cli -ExtraArgs setup,wizard
```

Tray Store package:

```powershell
pwsh ./Build/Store/Prepare-TrayStoreSubmission.ps1 -SubmissionMode None
pwsh ./Build/Store/Prepare-TrayStoreSubmission.ps1 -SkipBuild -SubmissionMode Plan
```

Notes:
- the packaging project is `Installer/IntelligenceX.Tray.Store/IntelligenceX.Tray.Store.wapproj`
- `Build\powerforge.dotnetpublish.json` enables typed App Installer generation for tray MSIX outputs, including prompt/background update settings
- Store submission selects `*.msixupload` artifacts from `Artifacts/DotNetPublish/manifest.json`, which requires PSPublishModule/PowerForge `3.0.22` or newer
- the checked-in Store manifest identity/publisher is placeholder metadata for local packaging validation and must be replaced with the real Partner Center identity before production submission
- copy `Build/store.submit.tray.example.json` to ignored `Build/store.submit.tray.local.json`, then fill in the real `SellerId`, `TenantId`, `ClientId`, secret environment variable, and Partner Center `ApplicationId`
- the detailed Store playbook lives in `InternalDocs/build/tray-store-publishing.md`

`TestimoXRoot` is now resolved centrally for normal builds:
- `Directory.Build.props` picks up `TESTIMOX_ROOT` when set.
- otherwise the repo falls back to sibling `..\TestimoX` / `..\..\TestimoX` layouts.
- use `-TestimoXRoot` only when you need to override that default.

Signing is also resolved centrally for the normal case:
- prefer `CERT_THUMBPRINT` when you want one default code-signing certificate for the repo
- `Build-Product.ps1 -SignInstaller` and `Build-Release.ps1 -SignInstaller` now use that thumbprint automatically
- `-SignThumbprint` still wins when you need to override it for one run
- `-SignTimeoutSeconds` caps each signing invocation so a stuck Windows SDK `signtool.exe` fails through the configured signing policy instead of hanging the release
- `-SignSubjectName`, `-SignCsp`, and `-SignKeyContainer` remain available as advanced escape hatches

Keep these specialist helpers:

- `Advanced\Publish-Plugins.ps1`
  - thin wrapper over `powerforge plugin pack`
  - shares the repo plugin/package catalog in `Build\powerforge.plugins.json`
- `Advanced\Build-Reviewer.ps1`
  - thin compatibility wrapper over `Build-Product.ps1 -ConfigPath Build\release.reviewer.json`
  - use `-PublishGitHub` to replace assets on the stable `reviewer-latest` release
- `Advanced\Package-Portable.ps1`
  - fallback/manual portable bundle helper
  - can smoke-test the finished bundle with `-SmokeScenarioPreset runtime-only` or `-SmokeScenarioPreset runtime-and-toolful`
- `Chat\Test-PortableChatBundle.ps1`
  - direct packaged-bundle smoke runner
  - accepts explicit `-ScenarioFile` values or the same named presets for quick validation
- `Advanced\Build-Installer.ps1`
  - fallback/manual MSI helper
- `Chat\Run-Chat*.ps1`
  - chat runtime and validation harness scripts
- `Chat\Compare-ChatScenarioReports.ps1`, `Chat\Get-ChatScenarioCoverage.ps1`
  - scenario analysis helpers
- `Internal\Complete-PortableBundle.ps1`
  - thin bundle-finishing helper reused by the publish/bundle scripts
  - delegates generic archive/delete/metadata work to `powerforge dotnet bundle-postprocess`
- `Internal\Export-PluginFolders.ps1`
  - thin wrapper over `powerforge plugin export`
  - repo-specific choices now live in `Build\powerforge.plugins.json`
- `Internal\Resolve-TestimoXRoot.ps1`
  - shared private-engine root resolver used by workspace/plugin scripts
- `Internal\Resolve-ReleaseDefaults.ps1`
  - shared release helpers used by portable/installer/release scripts
- `Internal\Build.ScriptSupport.ps1`
  - shared console output + strict invocation helpers used by the front-door scripts

The main workspace-validation logic is no longer owned by `Build-Workspace.ps1`, and the normal publish path no longer owns that orchestration either.
`Build-Workspace.ps1` now forwards into `powerforge workspace validate`, and `Build-Product.ps1` forwards into `powerforge release`, so the readable source of truth lives in `workspace.validation.json`, `release.json`, and `powerforge.dotnetpublish.json`.
`Build-Release.ps1` now relies on the same unified release engine for the normal app flow, including final release staging into `nuget`, `portable`, `installer`, `tools`, and `metadata`.
The wrapper now expresses only high-level release intent and lets PowerForge decide which internal DotNetPublish steps still need to run.
The checked-in `release.json` packages the dependency-light `IntelligenceX` SDK before `IntelligenceX.Storage.SQLite` and uses the unified `UploadReady` staging + Winget manifest flow for desktop-app release handoff.
`Build-Release.ps1` now stays thin even when publishing: it forwards publish intent into `powerforge release`, and the top-level `GitHub` section in `Build\release.json` owns the unified repo release behavior instead of a repo-local publish helper.
`Build-Project.ps1` is intentionally limited to public NuGet packages. It uses `Build\project.build.json`, keeping package publication independent from private workspace validation, desktop-app Winget assets, and installer tooling. Use `Build-Product.ps1` only when you intentionally need the wider app/tool release graph.
User-supplied `-StageRoot`, `-OutputRoot`, `-ManifestJsonPath`, and `-ChecksumsPath` values are resolved from the repo root now, so `.\Artifacts\...` behaves the way it looks from the shell prompt.
Set `POWERFORGE_CLI_PATH` when you want the wrappers to use a specific built CLI or script explicitly instead of auto-resolving a sibling PSPublishModule checkout.

The old standalone publish wrappers for CLI/chat/tray were removed because `Build-Product.ps1` now covers those targets through PowerForge.
