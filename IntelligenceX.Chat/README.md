# IntelligenceX.Chat

The chat service, console host and client behind IntelligenceX chat. IX Desktop (`IntelligenceX.Desktop/`) is the app that shows it.

## Runtime Entry Points

Use scripts from repo root `Build\` as the canonical entrypoint surface:

- `Build\Run-Project.ps1` - Unified runtime entrypoint (`Desktop`, `Chat.Host`, `Chat.Service`, `Cli`)
- `Build\Chat\Run-Chat.ps1` - Console host (recommended default runtime)
- `Build\Chat\Run-Desktop.ps1` - IX Desktop with the service and tool packs
- `Build\Run-Project.ps1 -Target Chat.Service` - Service-only mode (advanced/debug)

### Run

Unified entrypoint:

```powershell
pwsh .\Build\Run-Project.ps1 -ListTargets
pwsh .\Build\Run-Project.ps1 -Target Desktop
pwsh .\Build\Run-Project.ps1 -Target Chat.Host -AllowRoot C:\Support\GitHub
pwsh .\Build\Run-Project.ps1 -Target Chat.Service -AllowRoot C:\Support\GitHub
pwsh .\Build\Run-Project.ps1 -Target Cli -ExtraArgs setup,wizard
```

Console host (recommended):

```powershell
pwsh .\Build\Chat\Run-Chat.ps1 -AllowRoot C:\Support\GitHub
```

IX Desktop:

```powershell
pwsh .\Build\Chat\Run-Desktop.ps1
```

Local repeatable scenario run (non-interactive, same real host/tools runtime):

```powershell
pwsh .\Build\Chat\Run-Chat.ps1 `
  -ScenarioFile .\IntelligenceX.Chat\scenarios\ad-reboot-local-10-turn.json `
  -ScenarioOutput .\artifacts\chat-scenarios
```

Live 10-turn harness run (real auth/tools, transcript + tool ledger JSON):

```powershell
pwsh .\Build\Chat\Run-ChatLiveConversation.ps1 `
  -ScenarioFile .\IntelligenceX.Chat\scenarios\ad-replication-health-10-turn.json `
  -ExpectedTurns 10 `
  -OutDir .\artifacts\chat-live
```

By default, live harness runs now apply `-TurnTimeoutSeconds 900` and `-ToolTimeoutSeconds 120` to avoid indefinite hangs in long turns. Set either to `0` to disable that timeout.

Live harness can also auto-select a scenario (no hardcoded file) using filter + tags:

`-ScenarioTags`, `-Tags`, `-LiveScenarioTags`, and `-LiveSuiteTags` are PowerShell string-array parameters.
Use one consistent convention in docs and scripts: comma-delimited array literal (recommended), for example `-ScenarioTags strict,live`.
Equivalent space-separated form also works (`-ScenarioTags strict live`), but examples below use comma-delimited arrays.
Do not pass a quoted CSV string (for example `-ScenarioTags "strict,live"`), because that is treated as one tag value.

```powershell
pwsh .\Build\Chat\Run-ChatLiveConversation.ps1 `
  -ScenarioFilter "*-10-turn.json" `
  -ScenarioTags strict,live `
  -ExpectedTurns 10 `
  -OutDir .\artifacts\chat-live
```

Live 10-turn harness suite run (tag-driven, no hardcoded single scenario):

```powershell
pwsh .\Build\Chat\Run-ChatLiveConversationSuite.ps1 `
  -ScenarioDir .\IntelligenceX.Chat\scenarios `
  -Filter "*-10-turn.json" `
  -Tags strict,live `
  -ExpectedTurns 10 `
  -OutDir .\artifacts\chat-live-suite
```

Scenario file formats:
- JSON object with `name` + `turns` (each turn can be a string or object with `user`/`name` and optional quality gates).
- Optional scenario-level `tags` array (for example `["ad","replication","strict"]`) for suite filtering.
- Optional scenario-level `defaults` object can apply strict assertion defaults to every turn; turn-level values still override.
  - `assert_clean_completion` (boolean)
  - `assert_tool_call_output_pairing` (boolean)
  - `assert_no_duplicate_tool_call_ids` (boolean)
  - `assert_no_duplicate_tool_output_call_ids` (boolean)
  - `max_no_tool_execution_retries` (integer >= 0)
  - `max_duplicate_tool_call_signatures` (integer >= 0)
- Turn-level quality gates:
  - `assert_contains` (string or array)
  - `assert_not_contains` (string or array)
  - `assert_matches_regex` (string or array; regex patterns that must match assistant output)
  - `assert_no_questions` (boolean; fails when assistant output contains question markers such as `?`/`？`)
  - `min_tool_calls` (integer >= 0)
  - `min_tool_rounds` (integer >= 0)
  - `require_tools` (string or array; all listed tool names must be called; supports `*` and `?` wildcards)
  - `require_any_tools` (string or array; at least one listed tool name must be called; supports `*` and `?` wildcards)
  - `forbid_tools` (string or array; listed tool names must not be called; supports `*` and `?` wildcards)
  - `forbid_tool_input_values` (object; disallowed tool input values by key, for example `"machine_name": ["AD0"]`; each value can be a string or string array)
  - `assert_tool_output_contains` (string or array; expected evidence in tool output payloads)
  - `assert_tool_output_not_contains` (string or array; disallowed content in tool output payloads)
  - `assert_no_tool_errors` (boolean; when true, fails turn if any tool output envelope has `ok=false`)
  - `forbid_tool_error_codes` (string or array; disallow specific tool `error_code` values; supports `*` and `?` wildcards)
  - `assert_clean_completion` (boolean; default `true`; fails when assistant output includes partial/transport-failure markers)
  - `assert_tool_call_output_pairing` (boolean; defaults to `true` for tool-contract turns; enforces call/output `call_id` pairing integrity)
  - `assert_no_duplicate_tool_call_ids` (boolean; defaults to `true` for tool-contract turns)
  - `assert_no_duplicate_tool_output_call_ids` (boolean; defaults to `true` for tool-contract turns)
  - `max_no_tool_execution_retries` (integer >= 0; defaults to `0` for tool-contract turns)
  - `max_duplicate_tool_call_signatures` (integer >= 0; defaults to `1` for tool-contract turns)
- Plain text where each non-empty line is a user turn (`#` and `//` lines are ignored).

The host writes both markdown and JSON run artifacts under `artifacts/chat-scenarios` by default (or your `-ScenarioOutput` path). JSON includes per-turn transcript + full tool call/output ledger.

Included AD scenario seeds:
- `IntelligenceX.Chat/scenarios/ad-reboot-local-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-replication-health-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-cross-dc-followthrough-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-compaction-soak-cross-dc-24-turn.json`
- `IntelligenceX.Chat/scenarios/ad-eventlog-correlation-partial-failures-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-domainwide-reboot-followthrough-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-c400-transcript-cross-dc-fanout-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-eventlog-tool-capability-followthrough-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-other-dcs-go-ahead-followthrough-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-other-dcs-transcript-replay-guardrail-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-identity-correlation-przemyslaw-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-ldap-adws-health-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-ldap-go-ahead-followthrough-8-turn.json`
- `IntelligenceX.Chat/scenarios/ad-long-continuation-no-partials-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-transport-recovery-no-duplicate-replay-10-turn.json`
- `IntelligenceX.Chat/scenarios/ad-user-last-logon-przemyslaw-10-turn.json`

Included conversation-style scenario seeds:
- `IntelligenceX.Chat/scenarios/chat-natural-opener-capability-4-turn.json`
- `IntelligenceX.Chat/scenarios/chat-persona-dark-humor-4-turn.json`
- `IntelligenceX.Chat/scenarios/chat-blunt-persona-close-4-turn.json`
- `IntelligenceX.Chat/scenarios/chat-runtime-introspection-broad-3-turn.json`
- `IntelligenceX.Chat/scenarios/chat-runtime-introspection-natural-3-turn.json`

Run the conversation-style scenario suite locally:

```powershell
pwsh .\Build\Chat\Run-ChatScenarioSuite.ps1 `
  -ScenarioDir .\IntelligenceX.Chat\scenarios `
  -Filter "chat-*.json" `
  -OutDir .\artifacts\chat-scenarios-style
```

Included analysis-style scenario seeds:
- `IntelligenceX.Chat/scenarios/analysis-ad-replication-human-synthesis-6-turn.json`
- `IntelligenceX.Chat/scenarios/analysis-eventlog-human-correlation-5-turn.json`

Run the analysis-style scenario suite locally:

```powershell
pwsh .\Build\Chat\Run-ChatScenarioSuite.ps1 `
  -ScenarioDir .\IntelligenceX.Chat\scenarios `
  -Filter "analysis-*.json" `
  -OutDir .\artifacts\chat-scenarios-analysis
```

Batch run all built-in AD scenarios locally:

```powershell
pwsh .\Build\Chat\Run-ChatScenarioSuite.ps1 `
  -ScenarioDir .\IntelligenceX.Chat\scenarios `
  -Filter "ad-*-10-turn.json" `
  -OutDir .\artifacts\chat-scenarios
```

Run long-run compaction soak scenarios (20+ turns) with strict contracts:

```powershell
pwsh .\Build\Chat\Run-ChatCompactionSoakSuite.ps1 `
  -ScenarioDir .\IntelligenceX.Chat\scenarios `
  -OutDir .\artifacts\chat-compaction-soak
```

Run compaction soak with golden-baseline comparison (real host runtime + strict regression gate):

```powershell
pwsh .\Build\Chat\Run-ChatCompactionSoakBaseline.ps1 `
  -ScenarioDir .\IntelligenceX.Chat\scenarios `
  -OutDir .\artifacts\chat-compaction-soak `
  -GoldenDir .\artifacts\chat-compaction-soak\golden
```

To refresh golden baselines after an intentional behavior change:

```powershell
pwsh .\Build\Chat\Run-ChatCompactionSoakBaseline.ps1 `
  -ScenarioDir .\IntelligenceX.Chat\scenarios `
  -OutDir .\artifacts\chat-compaction-soak `
  -GoldenDir .\artifacts\chat-compaction-soak\golden `
  -UpdateGolden
```

Optional flags:
- `-NoBuild` to skip restore/build in repeated local runs.
- `-StopOnFailure` to stop on first failed scenario.
- `-ContinueOnError:$false` to fail a scenario immediately when a turn fails.
- `-Tags ad,strict` to run only scenarios that contain all listed tags.
- `-DisableDnsClientXPack` / `-DisableDomainDetectivePack` to keep OSS DNS/domain packs out of a run when profiling tool-count/context behavior.

One-command local quality preflight (strict scenario suite + optional live smoke run):

```powershell
pwsh .\Build\Chat\Run-ChatQualityPreflight.ps1 `
  -ScenarioFilter "*-10-turn.json"
```

To include a live 10-turn smoke run in the same preflight:

```powershell
pwsh .\Build\Chat\Run-ChatQualityPreflight.ps1 `
  -ScenarioFilter "*-10-turn.json" `
  -RunLiveHarness
```

If `-RunLiveHarness` is used without `-LiveScenarioFile`, preflight auto-selects the first scenario that matches `-LiveScenarioFilter` + `-LiveScenarioTags` (defaults: `*-10-turn.json`, `strict,live` where `-LiveScenarioTags strict,live` means two tags).

To include a tag-driven live harness suite run in the same preflight:

```powershell
pwsh .\Build\Chat\Run-ChatQualityPreflight.ps1 `
  -ScenarioFilter "*-10-turn.json" `
  -RunLiveHarnessSuite `
  -LiveSuiteTags strict,live
```

To run only strict AD continuation scenarios in preflight:

```powershell
pwsh .\Build\Chat\Run-ChatQualityPreflight.ps1 `
  -ScenarioFilter "ad-*-10-turn.json" `
  -ScenarioTags ad,strict,continuation
```

To include recovery unit tests (tool-pairing/transport retry guards) in preflight:

```powershell
pwsh .\Build\Chat\Run-ChatQualityPreflight.ps1 `
  -ScenarioFilter "*-10-turn.json" `
  -RunRecoveryUnitTests
```

To add a dedicated strict transport-recovery gate run (tags: `ad,strict,transport-recovery`) in the same preflight:

```powershell
pwsh .\Build\Chat\Run-ChatQualityPreflight.ps1 `
  -ScenarioFilter "*-10-turn.json" `
  -RunTransportRecoveryProfile `
  -RunRecoveryUnitTests
```

Compare two scenario JSON artifacts and optionally fail on regression:

```powershell
pwsh .\Build\Chat\Compare-ChatScenarioReports.ps1 `
  -BaseReport .\artifacts\chat-scenarios\baseline.json `
  -CurrentReport .\artifacts\chat-scenarios\candidate.json `
  -FailOnRegression
```

Summarize scenario coverage and strictness (console + optional markdown):

```powershell
pwsh .\Build\Chat\Get-ChatScenarioCoverage.ps1 `
  -Filter "ad-*-10-turn.json" `
  -OutFile .\artifacts\chat-scenarios\coverage.md
```

Service-only mode (advanced):

```powershell
pwsh .\Build\Run-Project.ps1 -Target Chat.Service -AllowRoot C:\Support\GitHub
```

ChatGPT login is cached under `%USERPROFILE%\\.intelligencex\\auth.json` by default, so after the first login the host should show:

`ChatGPT login: using cached token.`

## Runtime State And Storage

By default, the host, the service and IX Desktop share auth and use separate local state stores:

- Auth token cache (shared): `%USERPROFILE%\\.intelligencex\\auth.json`
  - Override: `INTELLIGENCEX_AUTH_PATH`
  - Account switching in Chat no longer deletes this store; it clears only runtime account pinning so existing accounts stay reusable without full reauth.
- IX Desktop settings and chats: `%LOCALAPPDATA%\\IntelligenceX\\Desktop`
- Service profile state (service CLI profiles): `%LOCALAPPDATA%\\IntelligenceX.Chat\\state.db`
- Runtime staging (temporary service runtime copy): `%TEMP%\\IntelligenceX.Chat\\service-runtime\\<guid>`
- IPC channel: named pipe `intelligencex.chat` for a service started by itself, `intelligencex.desktop.<process id>` for the one IX Desktop starts

### Compatibility Wrappers

`IntelligenceX.Chat\run-host.ps1` and `IntelligenceX.Chat\run-service.ps1` remain available and now delegate to `Build\` scripts.

## Chat Service

This repo also includes a minimal local execution service:

- `IntelligenceX.Chat.Abstractions` (typed NDJSON protocol + `System.Text.Json` source generation, AOT-friendly)
- `IntelligenceX.Chat.Service` (named-pipe server, OpenAI native provider, tool execution)

Direct run (named pipe; default pipe name is `intelligencex.chat`):

```powershell
dotnet run --project .\\IntelligenceX.Chat.Service --framework net10.0-windows -- --allow-root C:\\Support\\GitHub
```

Protocol notes: `Docs/service-protocol.md`

## Architecture

The UI is split from execution: IX Desktop shows the chat, and the service runs the provider client and the tools and returns structured results. That keeps tool execution reusable outside the UI.

## Docs

Start here: `Docs/index.md`
