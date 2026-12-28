# Repo Map

The ecosystem is intentionally split to keep dependencies optional and allow private/public sub-repos later.

## IntelligenceX (core)

Repo: `EvotecIT/IntelligenceX`

Responsibilities:
- Provider clients and transports (`IntelligenceX.OpenAI.*`, `IntelligenceX.Copilot.*`, etc.)
- Stable tool contract in the `IntelligenceX.Tools` namespace:
  - `ITool`
  - `ToolDefinition` / schema types
  - `ToolRegistry`
- Provider-specific tool-calling orchestration (for example `IntelligenceX.OpenAI.ToolCalling`)

Non-goals:
- Shipping domain-specific tool implementations (Email/AD/EventLog/etc.)

## IntelligenceX.Tools (tool packs)

Repo: `EvotecIT/IntelligenceX.Tools`

Responsibilities:
- Optional tool packs implementing `ITool`
- Owns dependencies per domain

Examples:
- `IntelligenceX.Tools.FileSystem` (cross-platform)
- `IntelligenceX.Tools.Email` (Mailozaurr/MailKit/MimeKit)
- `IntelligenceX.Tools.System` (OS/system helpers)
- Future Windows-only packs:
  - `IntelligenceX.Tools.ADPlayground`
  - `IntelligenceX.Tools.EventLog` (EventViewerX)

## IntelligenceX.Chat and IX Desktop

`IntelligenceX.Chat/` holds the chat service, console host and client. `IntelligenceX.Desktop/` is the app: it shows chats and settings and leaves tools and providers to the service.

Non-goals:
- Tool implementations (stay in `IntelligenceX.Tools`)
- Provider-specific contracts (stay in `IntelligenceX`)
