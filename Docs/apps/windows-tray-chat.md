---
title: IX Desktop
description: Run IX Desktop from source for local AI chat with tools, and agents, limits and decisions at a glance.
---

# IX Desktop

IX Desktop is the IntelligenceX desktop app. It lives in the notification area, opens a window for chat and agents, and can show a small notch at the edge of the screen. It uses the `IntelligenceX.Chat` service in this repository for chat.

## Run from source

```powershell
pwsh ./Build/Chat/Run-Desktop.ps1
```

This builds the app, puts the chat service and the tool packs beside it and opens the window. Chat needs Windows.

To chat in a console instead:

```powershell
pwsh ./Build/Chat/Run-Chat.ps1 -AllowRoot C:\Support\GitHub
```

## Pages

- **Agents** lists what waits for you, with its answers or a button that opens it, then the running work, your limits and your machines. Choose a project to see only its agents, or click an agent on this PC to open its session or folder. With a Ledger it also shows whether the Ledger works, the sign-ins on each machine and what changed lately.
- **GitHub** shows your open pull requests with their checks and reviews, the reviews asked of you and recent activity. It reads nothing until you choose **Show my pull requests**, and then uses the token in `INTELLIGENCEX_GITHUB_TOKEN`, `GITHUB_TOKEN` or `GH_TOKEN` if one is set, otherwise the sign-in of the GitHub CLI.
- **Usage** shows each limit with its reset time, saved resets, and tokens and cost by day and model. History comes from the logs on your PC. Limits come from a Ledger if you use one. To ask the providers directly, turn on **Read limits with my sign-ins** in the tray menu.

Costs are worked out from the providers' API prices. With a subscription you pay its price instead.

## Related docs

- [IX Chat Overview](/docs/chat/overview/)
- [IX Chat Quickstart](/docs/chat/quickstart/)
- [IX Chat Architecture](/docs/chat/architecture/)
- [Chat: Local Providers](/docs/apps/chat-local-providers/)
