import Foundation

public actor IXCodexConversation {
    private let client: IXCodexClient
    private let sessionID: String
    private let maximumHistoryItemsBeforeCompaction: Int
    private var history: [IXJSONValue] = []
    private var streamedText = ""
    private var generation: UInt64 = 0
    private var activeRunID: UUID?
    private var activeRunTask: (
        id: UUID,
        task: Task<IXCodexRunResult, Error>
    )?

    public init(
        client: IXCodexClient,
        sessionID: String = UUID().uuidString,
        maximumHistoryItemsBeforeCompaction: Int = 96
    ) {
        self.client = client
        self.sessionID = sessionID
        self.maximumHistoryItemsBeforeCompaction = max(
            8,
            maximumHistoryItemsBeforeCompaction
        )
    }

    public func reset() {
        generation &+= 1
        activeRunTask?.task.cancel()
        activeRunTask = nil
        activeRunID = nil
        streamedText = ""
        history.removeAll(keepingCapacity: true)
    }

    public func restoreTranscript(
        _ messages: [IXCodexTranscriptMessage]
    ) {
        generation &+= 1
        activeRunTask?.task.cancel()
        activeRunTask = nil
        activeRunID = nil
        streamedText = ""
        history = messages.compactMap { message in
            let text = message.text.trimmingCharacters(
                in: .whitespacesAndNewlines
            )
            var content: [IXJSONValue] = []
            if !text.isEmpty {
                content.append(.object([
                    "type": .string(
                        message.role == .user
                            ? "input_text"
                            : "output_text"
                    ),
                    "text": .string(text),
                ]))
            }
            if message.role == .user {
                content.append(contentsOf: message.images.map { image in
                    .object([
                        "type": .string("input_image"),
                        "image_url": .string(
                            "data:\(image.mimeType);base64,\(image.data.base64EncodedString())"
                        ),
                        "detail": .string(IXImageDetail.high.rawValue),
                    ])
                })
            }
            guard !content.isEmpty else { return nil }
            return .object([
                "type": .string("message"),
                "role": .string(message.role.rawValue),
                "content": .array(content),
            ])
        }
    }

    public func run(
        input: [IXCodexInput],
        instructions: String,
        tools: [IXCodexToolDefinition] = [],
        executor: (any IXCodexToolExecuting)? = nil,
        model: String? = nil,
        reasoningEffort: IXCodexReasoningEffort? = nil,
        responseOptions: IXCodexResponseOptions = .init(),
        webSearch: IXCodexWebSearchOptions? = nil,
        imageGeneration: IXCodexImageGenerationOptions? = nil,
        maximumToolRounds: Int = 6,
        approveTools: IXCodexToolApprovalHandler? = nil,
        completeToolRound: IXCodexToolRoundCompletionProvider? = nil,
        continuationTools: IXCodexContinuationToolProvider? = nil,
        onTextDelta: IXCodexTextDeltaHandler? = nil
    ) async throws -> IXCodexRunResult {
        guard activeRunTask == nil else {
            throw IXCodexError.conversationBusy
        }
        let taskID = UUID()
        let task = Task { [self] in
            try await runImpl(
                input: input,
                instructions: instructions,
                tools: tools,
                executor: executor,
                model: model,
                reasoningEffort: reasoningEffort,
                responseOptions: responseOptions,
                webSearch: webSearch,
                imageGeneration: imageGeneration,
                maximumToolRounds: maximumToolRounds,
                approveTools: approveTools,
                completeToolRound: completeToolRound,
                continuationTools: continuationTools,
                onTextDelta: onTextDelta
            )
        }
        activeRunTask = (taskID, task)
        defer {
            if activeRunTask?.id == taskID {
                activeRunTask = nil
            }
        }
        return try await withTaskCancellationHandler {
            try await task.value
        } onCancel: {
            task.cancel()
        }
    }

    private func runImpl(
        input: [IXCodexInput],
        instructions: String,
        tools: [IXCodexToolDefinition],
        executor: (any IXCodexToolExecuting)?,
        model: String?,
        reasoningEffort: IXCodexReasoningEffort?,
        responseOptions: IXCodexResponseOptions,
        webSearch: IXCodexWebSearchOptions?,
        imageGeneration: IXCodexImageGenerationOptions?,
        maximumToolRounds: Int,
        approveTools: IXCodexToolApprovalHandler?,
        completeToolRound: IXCodexToolRoundCompletionProvider?,
        continuationTools: IXCodexContinuationToolProvider?,
        onTextDelta: IXCodexTextDeltaHandler?
    ) async throws -> IXCodexRunResult {
        guard activeRunID == nil else { throw IXCodexError.conversationBusy }
        guard maximumToolRounds >= 0 else {
            throw IXCodexError.invalidResponse(
                "maximumToolRounds must be zero or greater"
            )
        }
        try Task.checkCancellation()
        let runID = UUID()
        let expectedGeneration = generation
        activeRunID = runID
        streamedText = ""
        defer {
            if activeRunID == runID {
                activeRunID = nil
                streamedText = ""
            }
        }
        let userMessage = try makeUserMessage(input)
        var pendingHistory = history
        pendingHistory.append(userMessage)
        var allCalls: [IXCodexToolCall] = []
        var aggregateUsage: IXCodexUsage?
        var serviceTiers: [String] = []
        var availableTools = tools
        let guardedTextDelta: IXCodexTextDeltaHandler = { delta in
            guard !Task<Never, Never>.isCancelled,
                  await self.recordDelta(delta, runID: runID, expectedGeneration: expectedGeneration)
            else { return }
            await onTextDelta?(delta)
        }

        for round in 0...maximumToolRounds {
            var compactedThisRound = false
            if pendingHistory.count > maximumHistoryItemsBeforeCompaction {
                do {
                    pendingHistory = try await client.compact(
                        input: pendingHistory,
                        sessionID: sessionID,
                        instructions: instructions,
                        model: model
                    )
                    compactedThisRound = true
                } catch is CancellationError {
                    throw CancellationError()
                } catch {
                    // Proactive compaction is optional. A context-limit error
                    // still uses the authoritative recovery path below.
                }
            }
            try validateActiveRun(runID, expectedGeneration: expectedGeneration)
            streamedText = ""
            let turn: IXCodexTurn
            do {
                turn = try await client.response(
                    input: pendingHistory,
                    sessionID: sessionID,
                    instructions: instructions,
                    tools: availableTools,
                    model: model,
                    reasoningEffort: reasoningEffort,
                    responseOptions: responseOptions,
                    webSearch: webSearch,
                    imageGeneration: imageGeneration,
                    onTextDelta: onTextDelta == nil ? nil : guardedTextDelta,
                    onBufferedInterruption: guardedTextDelta
                )
            } catch {
                if isActiveRun(runID, expectedGeneration: expectedGeneration) {
                    retainInterruptedText(after: pendingHistory)
                }
                try validateActiveRun(runID, expectedGeneration: expectedGeneration)
                if !streamedText.isEmpty { throw error }
                guard let codexError = error as? IXCodexError,
                      !compactedThisRound,
                      Self.isContextLimitError(codexError) else {
                    throw error
                }
                let compacted: [IXJSONValue]
                do {
                    compacted = try await client.compact(
                        input: pendingHistory,
                        sessionID: sessionID,
                        instructions: instructions,
                        model: model
                    )
                } catch {
                    try validateActiveRun(
                        runID,
                        expectedGeneration: expectedGeneration
                    )
                    throw error
                }
                try validateActiveRun(
                    runID,
                    expectedGeneration: expectedGeneration
                )
                pendingHistory = compacted
                do {
                    turn = try await client.response(
                        input: pendingHistory,
                        sessionID: sessionID,
                        instructions: instructions,
                        tools: availableTools,
                        model: model,
                        reasoningEffort: reasoningEffort,
                        responseOptions: responseOptions,
                        webSearch: webSearch,
                        imageGeneration: imageGeneration,
                        onTextDelta: onTextDelta == nil ? nil : guardedTextDelta,
                        onBufferedInterruption: guardedTextDelta
                    )
                } catch {
                    if isActiveRun(runID, expectedGeneration: expectedGeneration) {
                        retainInterruptedText(after: pendingHistory)
                    }
                    try validateActiveRun(runID, expectedGeneration: expectedGeneration)
                    throw error
                }
            }
            try validateActiveRun(runID, expectedGeneration: expectedGeneration)
            try Self.validateToolCalls(
                turn.toolCalls,
                areOfferedBy: availableTools
            )
            if let tier = turn.serviceTier, !serviceTiers.contains(tier) {
                serviceTiers.append(tier)
            }
            if let usage = turn.usage {
                aggregateUsage = aggregateUsage?.adding(usage) ?? usage
            }
            pendingHistory.append(contentsOf: turn.replayItems.map(normalizeReplayItem))
            if turn.toolCalls.isEmpty {
                history = pendingHistory
                return IXCodexRunResult(
                    turn: turn,
                    toolCalls: allCalls,
                    usage: aggregateUsage,
                    serviceTiers: serviceTiers
                )
            }
            guard round < maximumToolRounds, let executor else {
                throw IXCodexError.toolLoopLimitExceeded
            }
            try Task.checkCancellation()
            let confirmationDefinitions = availableTools.filter { definition in
                definition.requiresConfirmation && turn.toolCalls.contains {
                    $0.name == definition.name
                }
            }
            if !confirmationDefinitions.isEmpty {
                guard let approveTools else {
                    throw IXCodexError.toolConfirmationRequired(
                        confirmationDefinitions.map(\.name)
                    )
                }
                let names = Set(confirmationDefinitions.map(\.name))
                let calls = turn.toolCalls.filter {
                    names.contains($0.name)
                }
                let approved: Bool
                do {
                    approved = try await approveTools(
                        calls,
                        confirmationDefinitions
                    )
                } catch {
                    try validateActiveRun(
                        runID,
                        expectedGeneration: expectedGeneration
                    )
                    throw error
                }
                try validateActiveRun(
                    runID,
                    expectedGeneration: expectedGeneration
                )
                guard approved else {
                    throw IXCodexError.toolConfirmationDenied
                }
            }
            allCalls.append(contentsOf: turn.toolCalls)
            try Task.checkCancellation()
            let results = await executor.execute(turn.toolCalls)
            var resultsByCallID: [String: IXCodexToolResult] = [:]
            for result in results {
                resultsByCallID[result.callID] = result
            }
            var checkpointError: (any Error)?
            for call in turn.toolCalls {
                guard generation == expectedGeneration,
                      activeRunID == runID else {
                    throw CancellationError()
                }
                let output: String
                if let result = resultsByCallID[call.id] {
                    do {
                        output = String(
                            decoding: try result.output.encodedData(),
                            as: UTF8.self
                        )
                    } catch {
                        checkpointError = checkpointError ?? error
                        output = Self.unencodableToolResultOutput
                    }
                } else {
                    checkpointError = checkpointError ?? IXCodexError.invalidResponse(
                        "Tool executor returned no result for \(call.id)"
                    )
                    output = Self.missingToolResultOutput
                }
                pendingHistory.append(.object([
                    "type": .string(
                        call.kind == .custom
                            ? "custom_tool_call_output"
                            : "function_call_output"
                    ),
                    "call_id": .string(call.id),
                    "output": .string(output),
                ]))
            }
            // A tool may already have changed external state. Preserve the
            // canonical call/result checkpoint before asking the model to
            // continue so a transient follow-up failure cannot replay it.
            history = pendingHistory
            try validateActiveRun(runID, expectedGeneration: expectedGeneration)
            if let checkpointError {
                throw checkpointError
            }
            let completionText: String?
            do {
                completionText = try await completeToolRound?(
                    turn.toolCalls,
                    results
                )?.trimmingCharacters(in: .whitespacesAndNewlines)
            } catch {
                try validateActiveRun(
                    runID,
                    expectedGeneration: expectedGeneration
                )
                throw error
            }
            try validateActiveRun(runID, expectedGeneration: expectedGeneration)
            if let completionText, !completionText.isEmpty {
                pendingHistory.append(
                    Self.assistantMessage(text: completionText)
                )
                if onTextDelta != nil {
                    await guardedTextDelta(completionText)
                    try validateActiveRun(
                        runID,
                        expectedGeneration: expectedGeneration
                    )
                }
                history = pendingHistory
                return IXCodexRunResult(
                    turn: IXCodexTurn(text: completionText),
                    toolCalls: allCalls,
                    usage: aggregateUsage,
                    serviceTiers: serviceTiers
                )
            }
            if let continuationTools {
                let selectedTools: [IXCodexToolDefinition]
                do {
                    selectedTools = try await continuationTools(
                        turn.toolCalls,
                        results,
                        availableTools
                    )
                } catch {
                    try validateActiveRun(
                        runID,
                        expectedGeneration: expectedGeneration
                    )
                    throw error
                }
                try validateActiveRun(
                    runID,
                    expectedGeneration: expectedGeneration
                )
                try Self.validateContinuationTools(
                    selectedTools,
                    areSubsetOf: availableTools
                )
                availableTools = selectedTools
            }
            try Task.checkCancellation()
        }
        throw IXCodexError.toolLoopLimitExceeded
    }

    private static let missingToolResultOutput =
        #"{"ok":false,"error":"Tool executor returned no result; the outcome is unknown. Do not retry automatically."}"#
    private static let unencodableToolResultOutput =
        #"{"ok":false,"error":"Tool result could not be encoded; the outcome is unknown. Do not retry automatically."}"#

    private func recordDelta(_ delta: String, runID: UUID, expectedGeneration: UInt64) -> Bool {
        guard isActiveRun(runID, expectedGeneration: expectedGeneration) else { return false }
        streamedText += delta
        return true
    }

    /// Keep the visible draft and preceding tool checkpoints, never the unfinished calls.
    private func retainInterruptedText(after input: [IXJSONValue]) {
        guard !streamedText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        history = input + [Self.assistantMessage(text: streamedText + "\n[Interrupted response]")]
    }

    private func isActiveRun(
        _ runID: UUID,
        expectedGeneration: UInt64
    ) -> Bool {
        generation == expectedGeneration && activeRunID == runID
    }

    private func validateActiveRun(
        _ runID: UUID,
        expectedGeneration: UInt64
    ) throws {
        try Task.checkCancellation()
        guard isActiveRun(
            runID,
            expectedGeneration: expectedGeneration
        ) else {
            throw CancellationError()
        }
    }

    private static func validateContinuationTools(
        _ selectedTools: [IXCodexToolDefinition],
        areSubsetOf availableTools: [IXCodexToolDefinition]
    ) throws {
        var names = Set<String>()
        for definition in selectedTools {
            guard names.insert(definition.name).inserted else {
                throw IXCodexError.invalidResponse(
                    "Continuation tools contain duplicate definition \(definition.name)"
                )
            }
            guard availableTools.contains(definition) else {
                throw IXCodexError.invalidResponse(
                    "Continuation tool \(definition.name) was not offered in the preceding round"
                )
            }
        }
    }

    private static func validateToolCalls(
        _ calls: [IXCodexToolCall],
        areOfferedBy availableTools: [IXCodexToolDefinition]
    ) throws {
        let availableNames = Set(availableTools.map(\.name))
        for call in calls where !availableNames.contains(call.name) {
            throw IXCodexError.malformedToolCall(
                "ChatGPT requested \(call.name), which was not offered in this tool round."
            )
        }
    }

    private static func isContextLimitError(_ error: IXCodexError) -> Bool {
        guard case .requestFailed(let status, let message) = error,
              status == 400 || status == 413 else {
            return false
        }
        let normalized = message.lowercased()
        return normalized.contains("context_length_exceeded") ||
            normalized.contains("context window") ||
            normalized.contains("too many input tokens") ||
            normalized.contains("maximum context length")
    }

    private func makeUserMessage(_ input: [IXCodexInput]) throws -> IXJSONValue {
        let content = input.map { item -> IXJSONValue in
            switch item {
            case .text(let text):
                .object(["type": .string("input_text"), "text": .string(text)])
            case .image(let data, let mimeType, let detail):
                .object([
                    "type": .string("input_image"),
                    "image_url": .string("data:\(mimeType);base64,\(data.base64EncodedString())"),
                    "detail": .string(detail.rawValue),
                ])
            }
        }
        return .object([
            "type": .string("message"),
            "role": .string("user"),
            "content": .array(content),
        ])
    }

    private static func assistantMessage(text: String) -> IXJSONValue {
        .object([
            "type": .string("message"),
            "role": .string("assistant"),
            "content": .array([
                .object([
                    "type": .string("output_text"),
                    "text": .string(text),
                ]),
            ]),
        ])
    }

    private func normalizeReplayItem(_ item: IXJSONValue) -> IXJSONValue {
        guard var object = item.objectValue else { return item }
        let type = object["type"]?.stringValue
        guard ["custom_tool_call", "tool_call", "function_call"].contains(type) else {
            return item
        }
        let function = object["function"]?.objectValue
        guard let id = object["call_id"]?.stringValue
                ?? object["tool_call_id"]?.stringValue
                ?? object["id"]?.stringValue,
              let name = object["name"]?.stringValue ?? function?["name"]?.stringValue else {
            return item
        }
        let rawArguments = object["input"] ?? object["arguments"] ?? function?["arguments"] ?? .object([:])
        let arguments: String
        if let string = rawArguments.stringValue {
            arguments = string
        } else {
            arguments = (try? String(data: rawArguments.encodedData(), encoding: .utf8)) ?? "{}"
        }
        if type == "custom_tool_call" {
            object = [
                "type": .string("custom_tool_call"),
                "call_id": .string(id),
                "name": .string(name),
                "input": .string(arguments),
            ]
        } else {
            object = [
                "type": .string("function_call"),
                "call_id": .string(id),
                "name": .string(name),
                "arguments": .string(arguments),
            ]
        }
        return .object(object)
    }
}
