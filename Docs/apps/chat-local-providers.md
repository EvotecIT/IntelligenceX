---
title: Chat Runtime Modes and Local Providers
description: Configure IX Chat runtime modes for ChatGPT, Copilot, LM Studio, Azure OpenAI, Ollama, and other OpenAI-compatible providers.
---

# Chat Runtime Modes (ChatGPT, Copilot, LM Studio, Azure, Other Providers)

The chat service supports three runtime transports:

| Runtime Mode | Transport | Auth | Typical Use |
|---|---|---|---|
| ChatGPT Runtime | `native` | ChatGPT sign-in | OpenAI-native chat runtime |
| Copilot Subscription | `copilot-native` | GitHub sign-in or credential | Native Copilot HTTPS with your Copilot plan |
| Compatible HTTP | `compatible-http` | Optional API key | LM Studio, Ollama, Azure OpenAI, and other OpenAI-compatible endpoints |

Important:
- Runtime selection and sign-in are related but distinct.
- API keys are used only in `compatible-http`.
- `copilot-native` uses `COPILOT_GITHUB_TOKEN` when it is set, then the GitHub sign-in saved by IX Desktop, then `GH_TOKEN` or `GITHUB_TOKEN`. Compatible endpoint keys and ChatGPT login are separate.
- You can stay signed in to ChatGPT while using non-native runtime modes.

## IX Desktop

The first start asks what should write the answers:

- **ChatGPT** signs in through your browser.
- **GitHub Copilot** shows a short code to type on GitHub's page. It needs a GitHub account with a Copilot plan.
- **On this PC** lists LM Studio and Ollama when their servers run, and takes the address of any other server that speaks the OpenAI protocol, with a key when it asks for one.

IX then asks the model one short question, so you know it works before you start. Change the provider later in **Settings**, or pick another model beside the question box.

A server's key is encrypted for your Windows account and only goes to the address you typed it for. **Forget the key** removes it.

With more than one ChatGPT account, the provider list shows each of them, and **Add ChatGPT account** signs in with another. An account or provider doesn't get the messages you sent to a different one, and a ChatGPT account doesn't get older chats that don't say which account they belong to. A model on this PC gets the whole chat.

Models that can think for longer or shorter show that choice under the model list.

Local models are often loaded with a context of 8,192 tokens or less. IX then sends shorter instructions and only the few tools that fit the question. Long chats and large results still need more room, so load the model with a larger context when your hardware allows it.

## Security Model

- `http://` is rejected by default.
- For loopback `http://127.0.0.1/...` or `http://localhost/...`, you must opt in with `--openai-allow-insecure-http`.
- For non-loopback `http://` (not recommended), you must opt in with `--openai-allow-insecure-http-non-loopback`.

## Chat Host (Recommended For Local Use)

The simplest way to dogfood locally from this repo is the REPL host (`IntelligenceX.Chat.Host`).

Ollama example:

```powershell
pwsh ./Build/Chat/Run-Chat.ps1 `
  -AllowRoot C:\Support\GitHub `
  -OpenAITransport compatible-http `
  -OpenAIBaseUrl http://127.0.0.1:11434 `
  -OpenAIAllowInsecureHttp `
  -Model llama3.1
```

LM Studio example:

```powershell
pwsh ./Build/Chat/Run-Chat.ps1 `
  -AllowRoot C:\Support\GitHub `
  -OpenAITransport compatible-http `
  -OpenAIBaseUrl http://127.0.0.1:1234/v1 `
  -OpenAIAllowInsecureHttp `
  -Model <your-model>
```

Notes:
- `-OpenAIBaseUrl` can be either `http://host:port` or `http://host:port/v1`. IntelligenceX normalizes it to `/v1/` internally.
- For local providers, `-OpenAIApiKey` is usually optional (many servers ignore it).

Copilot subscription example:

```powershell
pwsh ./Build/Chat/Run-Chat.ps1 `
  -AllowRoot C:\Support\GitHub `
  -OpenAITransport copilot-native `
  -Model gpt-5.3-codex
```

## Chat Service (When Embedding In An App)

`IntelligenceX.Chat.Service` is a JSONL/named-pipe service designed to be started/managed by a UI (desktop app) or other supervisor.

Example:

```powershell
dotnet run --project IntelligenceX.Chat/IntelligenceX.Chat.Service/IntelligenceX.Chat.Service.csproj --framework net10.0-windows -- `
  --openai-transport compatible-http `
  --openai-base-url http://127.0.0.1:11434 `
  --openai-allow-insecure-http `
  --model llama3.1 `
  --allow-root C:\Support\GitHub
```

Copilot subscription service example:

```powershell
dotnet run --project IntelligenceX.Chat/IntelligenceX.Chat.Service/IntelligenceX.Chat.Service.csproj --framework net10.0-windows -- `
  --openai-transport copilot-native `
  --model gpt-5.3-codex `
  --allow-root C:\Support\GitHub
```

## Tool Calling Support

IntelligenceX will send OpenAI tool definitions (`tools`) and expects tool calls in `message.tool_calls`.

Provider compatibility varies:
- Some local servers fully support tool calling.
- Others ignore `tools` or return tool calls in non-standard shapes.

When tool calling is not supported by the provider, the chat still works but tools will not be invoked.

## Current Limitations

- Image inputs are not supported for `compatible-http` yet (text + tools only).
