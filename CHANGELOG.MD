# Changelog

## Unreleased
- **Breaking:** .NET 8 and PowerShell 7.4 are no longer supported. Use .NET 10 and PowerShell 7.6 or later. .NET Standard 2.0 and .NET Framework 4.7.2 targets stay.
- Skip unsupported WSL SQLite metadata reads on Windows and preserve healthy roots with per-source diagnostics.
- Link local work snapshots through validated provider PR associations when the recorded checkout branch differs from the PR head, without inferring links from message text.
- Separate unresolved questions from execution state, keep asynchronous input acknowledgements from clearing questions, and treat normal Claude turn completion as idle. Expose controlled failure causes, observation freshness and session attention identity without retaining messages or answers.
- Reduce live work-state CPU with cached directory membership, incremental session evaluation, streamed state metadata and paced recovery for unavailable filesystem notifications. Add read-only real-root phase CPU measurement.
- Add a recent-only in-process work watcher with targeted file updates, one-second burst coalescing, safe JSONL append checkpoints, independent conditional GitHub refresh, and a two-day default for native consumers.
- Evaluate known unfinished turns after collection using the latest same-root Desktop/log activity, preserving explicit completion, interruption and waiting signals.
- Add metadata-only Codex and Claude work snapshots, GitHub PR/check and review signals, attention rules, and `agents status --json`.
- Add generated snapshot JSON and a .NET 10 Native AOT smoke consumer for native applications.
- Support command-line Native AOT publishing through project references without changing normal library build or package targets.
- IntelligenceX.Chat.Host now defaults to parallel tool calls (`ParallelToolCalls = true`).
  Use `--no-parallel-tools` to force serial tool execution.
- Swift: lower Realtime voice start-up latency with opt-in APIs; default behaviour is unchanged.
  - `IXRealtimeWebRTCSession.prewarm(priority:)` creates the WebRTC peer connection factory in the background before the first `connect()`.
  - `IXRealtimeAudioSessionReservation.prepare(profile:)` / `release()` activate the voice audio session ahead of `connect()` with reference-counted ownership.
  - `IXURLSessionRealtimeWebSocketConnector(session:)` reuses a caller-owned `URLSession`; `defaultSessionConfiguration()` exposes the default policy.
  - `IXRealtimeClientSecretPrefetcher` mints a client secret ahead of time, hands it out once while enough lifetime remains, joins in-flight mints, and supports `invalidate()`; `IXRealtimeClientSecretRequest.minimal(options:scope:)` mints a content-free secret.
- Support OpenAI's GPT-Live API (`/v1/live/sessions`) and `gpt-live-1.2` live video input. Realtime defaults are unchanged.
  - .NET: `OpenAILiveClient.CreateWebRtcSessionAsync` exchanges a WebRTC offer for a Live session with an API key or the ChatGPT OAuth bundle. `OpenAIModelCatalog.DefaultLiveModel` is `gpt-live-1.2`.
  - Swift: `IXLiveClient`, `IXLiveSessionOptions`, `IXLiveEvent` and `IXLiveClientEvent` cover the Live session request, server events, client delegation and Responses delegation tool results.
  - Swift: `IXRealtimeWebRTCSession(liveClient:options:)` starts a Live WebRTC session. With `sendsVideo`, the offer carries a send-only H.264 video section, and `startCameraVideo(position:)`, `startScreenVideo()` (ReplayKit in-app capture), `sendVideoFrame(_:timestampNanoseconds:)` and `stopVideo()` share the camera, the app's screen or custom frames without renegotiating.
  - `IXLiveVoice` (Swift) and `OpenAILiveVoices` (.NET) list the built-in Live voices, including the ten added with GPT-Live-1.2, and accept custom voice IDs.
- Swift: `IXCodexResponseOptions.promptCacheKey` sets a stable `prompt_cache_key` across conversations, and `IXCodexUsage.cachedInputTokens` reports `input_tokens_details.cached_tokens`.

## 0.1.0
- Initial library scaffold.
