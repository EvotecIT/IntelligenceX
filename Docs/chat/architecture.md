---
title: IX Chat Architecture
description: How IX Desktop, the chat service and the tool packs work together.
---

# IX Chat Architecture

The app that shows the chat and the service that answers run as separate processes.

```mermaid
flowchart LR
    classDef ui fill:#BAE6FD,stroke:#0369A1,color:#082F49,stroke-width:2px;
    classDef host fill:#DDD6FE,stroke:#5B21B6,color:#2E1065,stroke-width:2px;
    UI["IX Desktop<br/><br/>- Window, tray icon and notch<br/>- Shows chats and tool steps<br/>- Asks before a change"]
    HOST["Chat service<br/><br/>- AI providers<br/>- Tool execution"]
    UI <-->|"Named pipe (JSON lines)"| HOST

    class UI ui;
    class HOST host;
```

## IX Desktop

An [Avalonia](https://avaloniaui.net/) app. It starts the chat service when it needs it, talks to it through `IntelligenceX.Chat.Client`, and stops it again when the app closes.

## Chat service

`IntelligenceX.Chat.Service` connects to ChatGPT, GitHub Copilot or a local model server, loads the tool packs and runs the tools the model asks for. Tools that can change something stay off unless you approve a change, and then only for that answer.

`IntelligenceX.Chat.Host` offers the same chat in a console, without the desktop app.

## Named pipe

The app and the service exchange one JSON message per line over a named pipe. Each request carries an id, and the service sends text, tool steps and the final answer with the same id.

## Where data is kept

| Data | Location |
|---|---|
| Settings | `%LOCALAPPDATA%\IntelligenceX\Desktop\settings.json` |
| Chats | `%LOCALAPPDATA%\IntelligenceX\Desktop\chats` |
| Log | `%LOCALAPPDATA%\IntelligenceX\Desktop\desktop.log` |
| Sign-ins | `%USERPROFILE%\.intelligencex\auth.json` |

## Related

- [IX Chat Overview](/docs/chat/overview/) -- Feature summary
- [Quickstart](/docs/chat/quickstart/) -- Install and run
- [Tool Packs](/docs/tools/overview/) -- Available tool packs
