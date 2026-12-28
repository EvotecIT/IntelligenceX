---
title: IX Chat Overview
description: Discover IX Chat, local AI conversations in IX Desktop with your choice of provider, saved chats and tools under your control.
---

# IX Chat

IX Chat is the chat in IX Desktop, an app that stays in the notification area. Your sign-ins, chats and choice of provider stay on your machine.

## Production Safety Notice

- IX Chat and enabled tool packs can execute commands, read/write files, and call external services.
- Do not attach IX Chat directly to production infrastructure, production secrets, or unattended auto-approval flows.
- Validate behavior in isolated dev/staging first, keep human review in the loop, and use least-privilege credentials.

## Key Features

- **Always at hand** -- Opens from the notification area
- **Your choice of provider** -- ChatGPT, GitHub Copilot, or a model on this PC through LM Studio, Ollama or another server that speaks the OpenAI protocol
- **Changes need approval** -- Tools that can change something stay off until you approve, and then only for that answer
- **Tool Calling** -- AI assistants can execute registered tool packs during conversations
- **Persistent Conversations** -- Chats are saved locally. Search, rename, pin or delete them in the sidebar
- **Keep asking** -- Questions you write during an answer go out one after another. Edit an earlier question or ask it again
- **Diagrams** -- Mermaid diagrams in an answer are drawn in the app's colors, and you can enlarge, copy or save them
- **Take it with you** -- Copy an answer, copy a table or save it as CSV or Excel, or save a whole chat as a Word document or Markdown
- **No IntelligenceX cloud** -- The app talks to the provider you picked, with your own sign-in

## How it works

| Component | Role |
|---|---|
| **IX Desktop** | Window, tray icon, notch and settings |
| **Chat service** (`IntelligenceX.Chat.Service`) | Talks to the AI provider and runs the tools |
| **Console host** (`IntelligenceX.Chat.Host`) | The same chat in a console |

## Getting Started

See the [Quickstart guide](/docs/chat/quickstart/) to install and run IX Chat.

## Related

- [Quickstart](/docs/chat/quickstart/) -- Install and launch IX Chat
- [Architecture](/docs/chat/architecture/) -- How the app and its service work together
- [Tool Packs](/docs/tools/overview/) -- Available tools for AI assistants
