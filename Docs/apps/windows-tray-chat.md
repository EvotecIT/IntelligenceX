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

## Related docs

- [IX Chat Overview](/docs/chat/overview/)
- [IX Chat Quickstart](/docs/chat/quickstart/)
- [IX Chat Architecture](/docs/chat/architecture/)
- [Chat: Local Providers](/docs/apps/chat-local-providers/)
