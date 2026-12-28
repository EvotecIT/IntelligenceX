---
title: IX Chat Quickstart
description: Install and run IX Chat on Windows.
---

# IX Chat Quickstart

Get IX Chat running on your Windows machine in a few minutes.

## Production Safety Notice

- This quickstart is intended for local development and evaluation workflows.
- Do not point IX Chat at production systems or production credentials until you have explicit policy controls and approvals in place.
- Use isolated test/staging environments first and keep a human approval step for any mutating tool actions.

## Prerequisites

- Windows 10 or Windows 11
- .NET 10 SDK to build from source

## Running the Console Host

The console host manages AI provider connections and tool execution:

```powershell
# Clone and build
git clone https://github.com/EvotecIT/IntelligenceX.git
cd IntelligenceX

# Run the console host
pwsh .\Build\Chat\Run-Chat.ps1 -AllowRoot C:\Support\GitHub
```

## Running IX Desktop

```powershell
pwsh .\Build\Chat\Run-Desktop.ps1
```

This builds the app with its chat service and tool packs and opens the window. Closing the window leaves IX Desktop in the notification area; its menu there quits it.

## First start

1. Pick what should write the answers: **ChatGPT**, **GitHub Copilot** or a model **on this PC**.
2. Sign in when asked. ChatGPT opens your browser, and GitHub Copilot shows a short code to type on GitHub's page.
3. IX asks the model one short question to check that it works.

[Chat runtime modes and local providers](/docs/apps/chat-local-providers/) explains each choice.

## Next Steps

- [Architecture](/docs/chat/architecture/) -- How the app and its service work together
- [Tool Packs](/docs/tools/overview/) -- Enable AI tool calling
- [Configuration](/docs/reviewer/configuration/) -- Shared configuration options
