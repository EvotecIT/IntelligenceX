using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.OpenAI;

namespace IntelligenceX.Chat.Service;

/// <summary>
/// Gives a new thread what was said before it. A thread lives in this process or on a local server, so a restart loses it while the
/// conversation stays on the person's screen.
/// </summary>
internal sealed partial class ChatServiceSession {
    private const int EarlierTurnsMaxChars = 24_000;
    private const double EarlierTurnsContextShare = 0.15d;

    // Every transport but the app server keeps its threads in the client, and some take an unknown id for an empty thread without a word.
    private readonly ConditionalWeakTable<IntelligenceXClient, ConcurrentDictionary<string, bool>> _threadsWithHistory = new();

    private bool HoldsHistory(IntelligenceXClient client, string threadId) =>
        client.TransportKind == OpenAITransportKind.AppServer || (_threadsWithHistory.TryGetValue(client, out var threads) && threads.ContainsKey(threadId));

    private void RememberHistoryIsHeld(IntelligenceXClient client, string threadId) => _threadsWithHistory.GetOrCreateValue(client)[threadId] = true;

    /// <summary>Puts as many of the latest turns before the text as fit. The newest one is shortened when it is too long on its own.</summary>
    internal static string PrependEarlierTurns(IReadOnlyList<ChatEarlierTurn>? turns, string text, long? localContextTokens) {
        if (turns is not { Count: > 0 }) {
            return text;
        }

        var left = localContextTokens is { } context
            ? (int)Math.Min(EarlierTurnsMaxChars, context * SchemaCharsPerToken * EarlierTurnsContextShare)
            : EarlierTurnsMaxChars;
        var kept = new List<string>();
        for (var index = turns.Count - 1; index >= 0 && left > 0; index--) {
            var question = (turns[index]?.Question ?? string.Empty).Trim();
            var answer = (turns[index]?.Answer ?? string.Empty).Trim();
            if (question.Length == 0 && answer.Length == 0) {
                continue;
            }

            var entry = "User: " + question + (answer.Length == 0 ? string.Empty : "\nAssistant: " + answer);
            if (entry.Length > left) {
                if (kept.Count > 0) {
                    break;
                }

                var end = char.IsHighSurrogate(entry[left - 1]) ? left - 1 : left;
                entry = entry[..end];
            }

            kept.Add(entry);
            left -= entry.Length;
        }

        if (kept.Count == 0) {
            return text;
        }

        kept.Reverse();
        return new StringBuilder("Earlier in this conversation, for context only:\n")
            .AppendJoin("\n\n", kept)
            .Append("\n\nThe message to answer now:\n")
            .Append(text)
            .ToString();
    }
}
