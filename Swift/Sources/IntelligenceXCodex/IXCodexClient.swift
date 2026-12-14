import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

public actor IXCodexClient {
    static let maximumBufferedStreamingResponseBytes = 32 * 1_024 * 1_024

    enum ToolWireFormat: CaseIterable {
        case functionNestedParameters
        case functionNestedInputSchema
        case functionFlatParameters
        case functionFlatInputSchema
        case customParameters
        case customInputSchema
    }

    private let configuration: IXCodexConfiguration
    private let authSession: IXCodexAuthSession
    private let httpClient: any IXHTTPClient
    let requestTimeoutInterval: TimeInterval
    private var preferredToolWireFormat: ToolWireFormat?
    private var modelCapabilities: [String: IXCodexModel] = [:]
    private var modelCapabilitiesAccountID: String?

    public init(
        configuration: IXCodexConfiguration = IXCodexConfiguration(),
        authSession: IXCodexAuthSession,
        httpClient: any IXHTTPClient = IXURLSessionHTTPClient(),
        requestTimeoutInterval: TimeInterval = 60
    ) {
        self.configuration = configuration
        self.authSession = authSession
        self.httpClient = httpClient
        self.requestTimeoutInterval = IXElapsedDeadline.normalized(requestTimeoutInterval)
    }

    public func models() async throws -> [IXCodexModel] {
        try await models(retryUnauthorized: true)
    }

    private func models(
        retryUnauthorized: Bool,
        recoveredBundle: IXCodexAuthSession.RequestAuthorization? = nil
    ) async throws -> [IXCodexModel] {
        let authorization = try await requestBundle(recoveredBundle)
        let bundle = authorization.bundle
        guard let accountID = bundle.accountID else {
            throw IXCodexError.invalidResponse("ChatGPT account ID is missing from the OAuth token")
        }
        var lastError: Error?
        var authorizationError: IXCodexError?
        for url in configuration.modelURLs {
            do {
                try await authSession.validateRequestGeneration(authorization)
                try Task.checkCancellation()
                var request = URLRequest(url: modelCatalogURL(from: url))
                request.httpMethod = "GET"
                applyHeaders(to: &request, bundle: bundle, accountID: accountID, sessionID: UUID().uuidString)
                let response = try await httpClient.send(request)
                try await authSession.validateRequestGeneration(authorization)
                try Task.checkCancellation()
                guard (200..<300).contains(response.statusCode) else {
                    throw responseError(response)
                }
                let value = try IXJSONValue.decode(response.body)
                guard let items = value.arrayValue
                    ?? value["models"]?.arrayValue
                    ?? value["data"]?.arrayValue
                else { throw IXCodexError.invalidResponse("Invalid model catalog.") }
                var seen = Set<String>()
                let models = items.compactMap { item -> IXCodexModel? in
                    guard let object = item.objectValue else { return nil }
                    if let visibility = object["visibility"]?.stringValue,
                       visibility != "list" {
                        return nil
                    }
                    guard
                          // Codex catalogs can expose an internal family ID and
                          // a request-ready slug. The Responses route accepts
                          // the slug, while the internal ID may be rejected for
                          // ChatGPT-backed accounts.
                          let id = (object["slug"]?.stringValue ?? object["id"]?.stringValue)?
                            .trimmingCharacters(in: .whitespacesAndNewlines),
                          !id.isEmpty, seen.insert(id).inserted else { return nil }
                    let reasoningItems = object["supported_reasoning_levels"]?.arrayValue
                        ?? object["supported_reasoning_efforts"]?.arrayValue
                        ?? object["supportedReasoningEfforts"]?.arrayValue
                        ?? []
                    let reasoning = reasoningItems.compactMap { value -> IXCodexReasoningOption? in
                        let effortValue = value["effort"]?.stringValue
                            ?? value["reasoning_effort"]?.stringValue
                            ?? value["reasoningEffort"]?.stringValue
                        guard let effortValue,
                              let effort = IXCodexReasoningEffort(rawValue: effortValue) else { return nil }
                        return IXCodexReasoningOption(
                            effort: effort,
                            description: value["description"]?.stringValue
                        )
                    }
                    let defaultEffortValue = object["default_reasoning_level"]?.stringValue
                        ?? object["default_reasoning_effort"]?.stringValue
                        ?? object["defaultReasoningEffort"]?.stringValue
                    return IXCodexModel(
                        id: id,
                        displayName: object["display_name"]?.stringValue
                            ?? object["displayName"]?.stringValue
                            ?? object["name"]?.stringValue,
                        description: object["description"]?.stringValue,
                        supportedReasoningEfforts: reasoning,
                        defaultReasoningEffort: defaultEffortValue.flatMap(IXCodexReasoningEffort.init(rawValue:)),
                        inputModalities: object["input_modalities"]?.arrayValue?.compactMap(\.stringValue),
                        serviceTiers: (object["service_tiers"]?.arrayValue ?? []).compactMap { value in
                            guard let id = value["id"]?.stringValue else { return nil }
                            return IXCodexServiceTierOption(id: id,
                                name: value["name"]?.stringValue,
                                description: value["description"]?.stringValue)
                        },
                        supportsTextVerbosity: object["support_verbosity"]?.boolValue,
                        supportsReasoningSummaryParameter: object["supports_reasoning_summary_parameter"]?.boolValue
                    )
                }
                try Task.checkCancellation()
                if !models.isEmpty {
                    modelCapabilitiesAccountID = accountID
                    modelCapabilities = Dictionary(models.map { ($0.id, $0) },
                        uniquingKeysWith: { _, latest in latest })
                    return models
                }
            } catch is CancellationError {
                throw CancellationError()
            } catch {
                try await authSession.validateRequestGeneration(authorization)
                try Task.checkCancellation()
                lastError = error
                if let rejection = error as? IXCodexError, rejection.requiresReauthorization {
                    authorizationError = rejection
                }
            }
        }
        try Task.checkCancellation()
        if let lastError = authorizationError ?? lastError {
            if let authError = lastError as? IXCodexError, authError.requiresReauthorization {
                if retryUnauthorized {
                    let recovered = try await authSession.recoverRejectedBundle(authorization)
                    guard recovered.bundle.accountID == accountID else { throw CancellationError() }
                    return try await models(retryUnauthorized: false, recoveredBundle: recovered)
                }
                // A second replacement supersedes this bounded attempt. Its
                // stale rejection must not revoke the latest authorization.
                let current = try await authSession.currentRequestBundle(authorization)
                guard let current, current.accountID == accountID,
                      current.accessToken == bundle.accessToken else {
                    throw CancellationError()
                }
            }
            throw lastError
        }
        try Task.checkCancellation()
        modelCapabilitiesAccountID = accountID
        modelCapabilities = [:]
        return []
    }

    public func accountUsage(
        retryUnauthorized: Bool = true
    ) async throws -> IXCodexAccountUsage {
        try await accountUsage(retryUnauthorized: retryUnauthorized, recoveredBundle: nil)
    }

    private func accountUsage(
        retryUnauthorized: Bool,
        recoveredBundle: IXCodexAuthSession.RequestAuthorization?
    ) async throws -> IXCodexAccountUsage {
        let authorization = try await requestBundle(recoveredBundle)
        let bundle = authorization.bundle
        guard let accountID = bundle.accountID else {
            throw IXCodexError.invalidResponse(
                "ChatGPT account ID is missing from the OAuth token"
            )
        }
        var request = URLRequest(url: configuration.accountUsageURL)
        request.httpMethod = "GET"
        request.setValue(
            "Bearer \(bundle.accessToken)",
            forHTTPHeaderField: "Authorization"
        )
        request.setValue(
            accountID,
            forHTTPHeaderField: "ChatGPT-Account-ID"
        )
        request.setValue(
            configuration.userAgent,
            forHTTPHeaderField: "User-Agent"
        )
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        let response = try await httpClient.send(request)
        try await authSession.validateRequestGeneration(authorization)
        if response.statusCode == 401 && retryUnauthorized {
            let recovered = try await authSession.recoverRejectedBundle(authorization)
            return try await accountUsage(retryUnauthorized: false, recoveredBundle: recovered)
        }
        try await validateRejectedRetry(response, authorization: authorization)
        guard (200..<300).contains(response.statusCode) else {
            throw responseError(response)
        }
        let usage = try IXCodexAccountUsage.decode(response.body)
        guard usage.resetCredits != nil else { return usage }
        var resetPayloads: [Data?] = []
        for path in ["rate-limit-reset-credits", "rate-limit-reset-credits/history"] {
            var resetRequest = request
            resetRequest.url = configuration.accountUsageURL.deletingLastPathComponent().appendingPathComponent(path)
            do {
                let result = try await httpClient.send(resetRequest, timeoutInterval: 10)
                resetPayloads.append((200..<300).contains(result.statusCode) ? result.body : nil)
            } catch {
                try Task.checkCancellation()
                resetPayloads.append(nil)
            }
            // A sign-out or account change invalidates optional reads too.
            try await authSession.validateRequestGeneration(authorization)
        }
        return try IXCodexAccountUsage.decode(response.body, resetDetails: resetPayloads[0], resetHistory: resetPayloads[1])
    }

    private func requestBundle(_ recovered: IXCodexAuthSession.RequestAuthorization?) async throws -> IXCodexAuthSession.RequestAuthorization {
        if let recovered { return try await authSession.validateRecoveredAuthorization(recovered) }
        return try await authSession.requestAuthorization()
    }

    private func validateRejectedRetry(_ response: IXHTTPResponse, authorization: IXCodexAuthSession.RequestAuthorization) async throws {
        let bundle = authorization.bundle
        guard response.statusCode == 401 else { return }
        let current = try await authSession.currentRequestBundle(authorization)
        guard let current, current.accountID == bundle.accountID,
              current.accessToken == bundle.accessToken else { throw CancellationError() }
    }

    private func modelCatalogURL(from url: URL) -> URL {
        guard url.path.hasSuffix("/backend-api/codex/models"),
              var components = URLComponents(url: url, resolvingAgainstBaseURL: false) else {
            return url
        }
        var queryItems = components.queryItems ?? []
        if !queryItems.contains(where: { $0.name == "client_version" }) {
            queryItems.append(URLQueryItem(
                name: "client_version",
                value: configuration.modelCatalogClientVersion
            ))
        }
        components.queryItems = queryItems
        return components.url ?? url
    }

    func responseWithinDeadline(
        input: [IXJSONValue],
        sessionID: String,
        instructions: String,
        tools: [IXCodexToolDefinition],
        model: String?,
        reasoningEffort: IXCodexReasoningEffort?,
        responseOptions: IXCodexResponseOptions = .init(),
        webSearch: IXCodexWebSearchOptions?,
        imageGeneration: IXCodexImageGenerationOptions?,
        onTextDelta: IXCodexTextDeltaHandler? = nil,
        onBufferedInterruption: IXCodexTextDeltaHandler? = nil,
        retryUnauthorized: Bool = true
    ) async throws -> IXCodexTurn {
        try IXCodexToolSchemaValidator.validate(tools)
        let authorization = try await requestBundle(nil)
        let requestedModel = model ?? configuration.defaultModel
        do {
            return try await sendResponse(
                input: input,
                sessionID: sessionID,
                instructions: instructions,
                tools: tools,
                model: requestedModel,
                reasoningEffort: reasoningEffort ?? configuration.defaultReasoningEffort,
                responseOptions: responseOptions,
                webSearch: webSearch,
                imageGeneration: imageGeneration,
                onTextDelta: onTextDelta,
                onBufferedInterruption: onBufferedInterruption,
                retryUnauthorized: retryUnauthorized,
                recoveredBundle: authorization
            )
        } catch let error as IXCodexError where
            model == nil && isUnsupportedModel(error) {
            for fallback in try await fallbackModels(excluding: requestedModel, authorization: authorization) {
                do {
                    return try await sendResponse(
                        input: input,
                        sessionID: sessionID,
                        instructions: instructions,
                        tools: tools,
                        model: fallback,
                        reasoningEffort: reasoningEffort ?? configuration.defaultReasoningEffort,
                        responseOptions: responseOptions,
                        webSearch: webSearch,
                        imageGeneration: imageGeneration,
                        onTextDelta: onTextDelta,
                        onBufferedInterruption: onBufferedInterruption,
                        retryUnauthorized: retryUnauthorized,
                        recoveredBundle: authorization
                    )
                } catch let retryError as IXCodexError where isUnsupportedModel(retryError) {
                    continue
                }
            }
            throw error
        }
    }

    func compactWithinDeadline(
        input: [IXJSONValue],
        sessionID: String,
        instructions: String,
        model: String?,
        retryUnauthorized: Bool = true,
        recoveredBundle: IXCodexAuthSession.RequestAuthorization? = nil
    ) async throws -> [IXJSONValue] {
        let authorization = try await requestBundle(recoveredBundle)
        let requestedModel = model ?? configuration.defaultModel
        do {
            return try await sendCompaction(
                input: input,
                sessionID: sessionID,
                instructions: instructions,
                model: requestedModel,
                retryUnauthorized: retryUnauthorized,
                authorization: authorization
            )
        } catch let error as IXCodexError where
            model == nil && isUnsupportedModel(error) {
            for fallback in try await fallbackModels(
                excluding: requestedModel,
                authorization: authorization
            ) {
                do {
                    return try await sendCompaction(
                        input: input,
                        sessionID: sessionID,
                        instructions: instructions,
                        model: fallback,
                        retryUnauthorized: retryUnauthorized,
                        authorization: authorization
                    )
                } catch let retryError as IXCodexError where
                    isUnsupportedModel(retryError) {
                    continue
                }
            }
            throw error
        }
    }

    private func sendCompaction(
        input: [IXJSONValue],
        sessionID: String,
        instructions: String,
        model: String,
        retryUnauthorized: Bool,
        authorization: IXCodexAuthSession.RequestAuthorization
    ) async throws -> [IXJSONValue] {
        try await authSession.validateRequestGeneration(authorization)
        try Task.checkCancellation()
        let bundle = authorization.bundle
        guard let accountID = bundle.accountID else {
            throw IXCodexError.invalidResponse(
                "ChatGPT account ID is missing from the OAuth token"
            )
        }
        var request = URLRequest(url: configuration.compactionURL)
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        applyHeaders(
            to: &request,
            bundle: bundle,
            accountID: accountID,
            sessionID: sessionID
        )
        request.httpBody = try IXJSONValue.object([
            "model": .string(model),
            "store": .bool(false),
            "stream": .bool(true),
            "instructions": .string(instructions),
            "input": .array(input),
        ]).encodedData()
        let response = try await httpClient.send(request)
        try await authSession.validateRequestGeneration(authorization)
        if response.statusCode == 401 && retryUnauthorized {
            let recovered = try await authSession.recoverRejectedBundle(authorization)
            return try await sendCompaction(
                input: input,
                sessionID: sessionID,
                instructions: instructions,
                model: model,
                retryUnauthorized: false,
                authorization: recovered
            )
        }
        try await validateRejectedRetry(response, authorization: authorization)
        guard (200..<300).contains(response.statusCode) else {
            throw responseError(response)
        }
        return try parseCompaction(response.body)
    }

    private func sendResponse(
        input: [IXJSONValue],
        sessionID: String,
        instructions: String,
        tools: [IXCodexToolDefinition],
        model: String,
        reasoningEffort: IXCodexReasoningEffort,
        responseOptions: IXCodexResponseOptions,
        webSearch: IXCodexWebSearchOptions?,
        imageGeneration: IXCodexImageGenerationOptions?,
        onTextDelta: IXCodexTextDeltaHandler?,
        onBufferedInterruption: IXCodexTextDeltaHandler? = nil,
        retryUnauthorized: Bool,
        recoveredBundle: IXCodexAuthSession.RequestAuthorization? = nil
    ) async throws -> IXCodexTurn {
        let authorization = try await requestBundle(recoveredBundle)
        let bundle = authorization.bundle
        guard let accountID = bundle.accountID else {
            throw IXCodexError.invalidResponse("ChatGPT account ID is missing from the OAuth token")
        }
        let responseOptions = modelCapabilitiesAccountID == accountID
            ? modelCapabilities[model]?.supportedResponseOptions(responseOptions) ?? responseOptions
            : responseOptions
        let formats: [ToolWireFormat]
        if tools.isEmpty {
            formats = [.functionNestedParameters]
        } else if let preferredToolWireFormat {
            formats = [preferredToolWireFormat]
                + ToolWireFormat.allCases.filter { $0 != preferredToolWireFormat }
        } else {
            formats = ToolWireFormat.allCases
        }
        var lastError: IXCodexError?
        for format in formats {
            try await authSession.validateRequestGeneration(authorization)
            try Task.checkCancellation()
            let body = buildRequestBody(
                input: input,
                sessionID: sessionID,
                instructions: instructions,
                tools: tools,
                model: model,
                reasoningEffort: reasoningEffort,
                responseOptions: responseOptions,
                webSearch: webSearch,
                imageGeneration: imageGeneration,
                toolWireFormat: format
            )
            var request = URLRequest(url: configuration.responsesURL)
            request.httpMethod = "POST"
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            applyHeaders(to: &request, bundle: bundle, accountID: accountID, sessionID: sessionID)
            request.httpBody = try body.encodedData()
            let response: IXHTTPResponse
            if let onTextDelta,
               let streamingClient = httpClient as?
                    any IXHTTPStreamingClient {
                response = try await bufferedStreamingResponse(
                    request,
                    client: streamingClient,
                    onTextDelta: onTextDelta
                )
            } else {
                response = try await httpClient.send(request)
            }
            try await authSession.validateRequestGeneration(authorization)
            if response.statusCode == 401 && retryUnauthorized {
                let recovered = try await authSession.recoverRejectedBundle(authorization)
                return try await sendResponse(
                    input: input,
                    sessionID: sessionID,
                    instructions: instructions,
                    tools: tools,
                    model: model,
                    reasoningEffort: reasoningEffort,
                    responseOptions: responseOptions,
                    webSearch: webSearch,
                    imageGeneration: imageGeneration,
                    onTextDelta: onTextDelta,
                    onBufferedInterruption: onBufferedInterruption,
                    retryUnauthorized: false,
                    recoveredBundle: recovered
                )
            }
            try await validateRejectedRetry(response, authorization: authorization)
            guard (200..<300).contains(response.statusCode) else {
                let error = responseError(response)
                lastError = error
                if isRetryableToolSchemaError(error), format != formats.last {
                    continue
                }
                throw error
            }
            if !tools.isEmpty { preferredToolWireFormat = format }
            do {
                return try parseTurn(response.body, imageGeneration: imageGeneration)
            } catch {
                // A send-only transport has no incremental callback. Recover
                // the partial draft once, without replaying streamed deltas.
                if let onBufferedInterruption, onTextDelta == nil || !(httpClient is any IXHTTPStreamingClient) {
                    var draft = ""
                    _ = try? IXCodexSSEParser().parse(response.body) { draft += $0 }
                    if !draft.isEmpty { await onBufferedInterruption(draft) }
                }
                throw error
            }
        }
        throw lastError ?? IXCodexError.invalidResponse("Tool schema fallback exhausted")
    }

    private func bufferedStreamingResponse(
        _ request: URLRequest,
        client: any IXHTTPStreamingClient,
        onTextDelta: IXCodexTextDeltaHandler
    ) async throws -> IXHTTPResponse {
        let response = try await client.stream(request)
        var body = Data()
        var lineBuffer = Data()
        for try await chunk in response.body {
            try Task.checkCancellation()
            guard body.count <= Self.maximumBufferedStreamingResponseBytes - chunk.count else {
                throw IXCodexError.invalidResponse(
                    "The streaming response exceeded the local safety limit"
                )
            }
            body.append(chunk)
            lineBuffer.append(chunk)
            while let newline = lineBuffer.firstIndex(of: 0x0A) {
                let lineData = Data(lineBuffer[..<newline])
                lineBuffer.removeSubrange(...newline)
                await emitTextDelta(
                    fromSSELine: lineData,
                    handler: onTextDelta
                )
            }
        }
        if !lineBuffer.isEmpty {
            await emitTextDelta(
                fromSSELine: lineBuffer,
                handler: onTextDelta
            )
        }
        return IXHTTPResponse(
            statusCode: response.statusCode,
            headers: response.headers,
            body: body
        )
    }

    private func emitTextDelta(
        fromSSELine lineData: Data,
        handler: IXCodexTextDeltaHandler
    ) async {
        guard var line = String(data: lineData, encoding: .utf8) else {
            return
        }
        line = line.trimmingCharacters(in: .whitespacesAndNewlines)
        guard line.hasPrefix("data:") else { return }
        let payload = line.dropFirst(5).trimmingCharacters(
            in: .whitespaces
        )
        guard payload != "[DONE]",
              let data = payload.data(using: .utf8),
              let event = try? IXJSONValue.decode(data),
              let eventType = event["type"]?.stringValue,
              eventType == "response.output_text.delta" ||
                  eventType == "response.refusal.delta",
              let delta = event["delta"]?.stringValue,
              !delta.isEmpty else {
            return
        }
        await handler(delta)
    }

    private func fallbackModels(
        excluding currentModel: String,
        authorization: IXCodexAuthSession.RequestAuthorization
    ) async throws -> [String] {
        var result: [String] = []
        var seen = Set([currentModel.lowercased()])
        func append(_ value: String) {
            let trimmed = value.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty, seen.insert(trimmed.lowercased()).inserted else { return }
            result.append(trimmed)
        }
        do {
            let discovered = try await models(retryUnauthorized: true, recoveredBundle: authorization)
            if !discovered.isEmpty {
                discovered.map(\.id).forEach(append)
                return result
            }
        } catch is CancellationError {
            throw CancellationError()
        } catch {
            // An unavailable catalog can use configured fallbacks only while
            // the original conversation still belongs to this authorization.
            try await authSession.validateRequestGeneration(authorization)
        }
        configuration.fallbackModels.forEach(append)
        return result
    }

    private func isUnsupportedModel(_ error: IXCodexError) -> Bool {
        guard case .requestFailed(_, let message) = error else { return false }
        let text = message.lowercased()
        return text.contains("model is not supported") && text.contains("chatgpt account")
    }

    private func isRetryableToolSchemaError(_ error: IXCodexError) -> Bool {
        guard case .requestFailed(let status, let message) = error, status == 400 || status == 422 else { return false }
        let text = message.lowercased()
        guard text.contains("tools") else { return false }
        return text.contains("unknown parameter")
            || text.contains("unknown field")
            || text.contains("unrecognized request argument")
            || (text.contains("missing required parameter") && text.contains(".name"))
    }

    private func applyHeaders(
        to request: inout URLRequest,
        bundle: IXCodexAuthBundle,
        accountID: String,
        sessionID: String
    ) {
        request.setValue("Bearer \(bundle.accessToken)", forHTTPHeaderField: "Authorization")
        request.setValue(accountID, forHTTPHeaderField: "chatgpt-account-id")
        request.setValue("responses=experimental", forHTTPHeaderField: "OpenAI-Beta")
        request.setValue(configuration.originator, forHTTPHeaderField: "originator")
        request.setValue(sessionID, forHTTPHeaderField: "session_id")
        request.setValue("text/event-stream", forHTTPHeaderField: "Accept")
        request.setValue(configuration.userAgent, forHTTPHeaderField: "User-Agent")
        request.timeoutInterval = requestTimeoutInterval
    }

    private func parseTurn(
        _ data: Data,
        imageGeneration: IXCodexImageGenerationOptions?
    ) throws -> IXCodexTurn {
        let parsed = try IXCodexSSEParser().parse(data)
        let response = parsed.completedResponse?.objectValue
        let completedItems = response?["output"]?.arrayValue ?? []
        let responseItems = completedItems.isEmpty ? parsed.streamedItems : completedItems
        var text = parsed.text
        var calls: [IXCodexToolCall] = []
        var images: [IXCodexImage] = []
        var citations: [IXCodexCitation] = []
        var webSearchActivities: [IXCodexWebSearchActivity] = []

        for item in responseItems {
            guard let object = item.objectValue else { continue }
            let type = object["type"]?.stringValue ?? ""
            if type == "message" {
                for part in object["content"]?.arrayValue ?? [] {
                    let partType = part["type"]?.stringValue
                    if partType == "output_text" {
                        citations.append(contentsOf: parseCitations(part))
                        if let value = part["text"]?.stringValue, parsed.text.isEmpty {
                            text += value
                        }
                    } else if partType == "refusal", let value = part["refusal"]?.stringValue, parsed.text.isEmpty {
                        text += value
                    }
                }
            } else if ["custom_tool_call", "tool_call", "function_call"].contains(type) {
                if let call = try parseToolCall(item) { calls.append(call) }
            } else if type == "image_generation_call",
                      let base64 = object["result"]?.stringValue,
                      let imageData = Data(base64Encoded: base64) {
                images.append(IXCodexImage(
                    id: object["id"]?.stringValue ?? object["call_id"]?.stringValue ?? UUID().uuidString,
                    data: imageData,
                    mimeType: imageMimeType(
                        object["output_format"]?.stringValue ?? imageGeneration?.outputFormat
                    ),
                    revisedPrompt: object["revised_prompt"]?.stringValue
                ))
            } else if type == "web_search_call" {
                webSearchActivities.append(parseWebSearchActivity(object))
            }
        }
        let normalizedText = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !normalizedText.isEmpty || !calls.isEmpty || !images.isEmpty else {
            let eventTypes = Array(Set(parsed.eventTypes)).sorted().joined(separator: ", ")
            let itemTypes = responseItems.compactMap { $0["type"]?.stringValue }
                .uniqued()
                .sorted()
                .joined(separator: ", ")
            let eventShapes = parsed.eventKeys
                .filter { key, _ in
                    key.contains("output_item") || key.contains("function_call_arguments")
                }
                .sorted { $0.key < $1.key }
                .map { "\($0.key)[\($0.value.joined(separator: ","))]" }
                .joined(separator: "; ")
            let diagnostics = [
                eventShapes.isEmpty ? nil : "shapes: \(eventShapes)",
                itemTypes.isEmpty ? nil : "items: \(itemTypes)",
                eventTypes.isEmpty ? nil : "events: \(eventTypes)",
            ].compactMap { $0 }.joined(separator: "; ")
            throw IXCodexError.invalidResponse(
                diagnostics.isEmpty
                    ? "ChatGPT returned no usable assistant output."
                    : "ChatGPT returned no usable assistant output (\(diagnostics))."
            )
        }
        guard response != nil else {
            throw IXCodexError.invalidResponse("ChatGPT stopped streaming before completing its response.")
        }
        return IXCodexTurn(
            responseID: response?["id"]?.stringValue,
            serviceTier: response?["service_tier"]?.stringValue,
            status: response?["status"]?.stringValue ?? "completed",
            text: normalizedText,
            toolCalls: calls.uniquedByID(),
            images: images,
            citations: citations.uniqued(),
            webSearchActivities: webSearchActivities,
            usage: response.flatMap(parseUsage),
            replayItems: responseItems
        )
    }

    private func parseCitations(_ contentPart: IXJSONValue) -> [IXCodexCitation] {
        (contentPart["annotations"]?.arrayValue ?? []).compactMap { annotation in
            guard annotation["type"]?.stringValue == "url_citation",
                  let rawURL = annotation["url"]?.stringValue,
                  let url = URL(string: rawURL),
                  let scheme = url.scheme?.lowercased(),
                  scheme == "https" || scheme == "http" else {
                return nil
            }
            return IXCodexCitation(
                title: annotation["title"]?.stringValue ?? url.host ?? rawURL,
                url: url,
                startIndex: annotation["start_index"]?.numberValue.map(Int.init),
                endIndex: annotation["end_index"]?.numberValue.map(Int.init)
            )
        }
    }

    private func parseWebSearchActivity(
        _ object: [String: IXJSONValue]
    ) -> IXCodexWebSearchActivity {
        let action = object["action"]?.objectValue
        let query = action?["query"]?.stringValue
        let queries = action?["queries"]?.arrayValue?.compactMap(\.stringValue)
            ?? query.map { [$0] }
            ?? []
        let sourceURLs: [URL] = (action?["sources"]?.arrayValue ?? []).compactMap {
            guard let rawURL = $0["url"]?.stringValue,
                  let url = URL(string: rawURL),
                  let scheme = url.scheme?.lowercased(),
                  scheme == "https" || scheme == "http" else {
                return nil
            }
            return url
        }
        return IXCodexWebSearchActivity(
            id: object["id"]?.stringValue ?? UUID().uuidString,
            status: object["status"]?.stringValue,
            action: action?["type"]?.stringValue,
            queries: queries,
            sourceURLs: sourceURLs
        )
    }

    private func parseCompaction(_ data: Data) throws -> [IXJSONValue] {
        let response: [String: IXJSONValue]?
        if let value = try? IXJSONValue.decode(data) {
            response = value.objectValue
        } else {
            let parsed = try IXCodexSSEParser().parse(data)
            response = parsed.completedResponse?.objectValue
        }
        let output = response?["output"]?.arrayValue ?? []
        let compacted = output.filter {
            $0["type"]?.stringValue == "compaction"
        }
        guard compacted.count == 1 else {
            throw IXCodexError.invalidResponse(
                "ChatGPT returned no usable conversation compaction."
            )
        }
        return output
    }

    private func parseUsage(
        _ response: [String: IXJSONValue]
    ) -> IXCodexUsage? {
        guard let usage = response["usage"]?.objectValue else { return nil }
        let input = Int(usage["input_tokens"]?.numberValue ?? 0)
        let output = Int(usage["output_tokens"]?.numberValue ?? 0)
        let reasoning = Int(
            usage["output_tokens_details"]?.objectValue?["reasoning_tokens"]?
                .numberValue ?? 0
        )
        let total = Int(
            usage["total_tokens"]?.numberValue ?? Double(input + output)
        )
        let cached = Int(
            usage["input_tokens_details"]?.objectValue?["cached_tokens"]?
                .numberValue ?? 0
        )
        return IXCodexUsage(
            inputTokens: input,
            outputTokens: output,
            reasoningTokens: reasoning,
            totalTokens: total,
            cachedInputTokens: max(0, cached)
        )
    }

    private func imageMimeType(_ outputFormat: String?) -> String {
        switch outputFormat?.lowercased() {
        case "jpeg", "jpg": "image/jpeg"
        case "webp": "image/webp"
        default: "image/png"
        }
    }

    private func parseToolCall(_ item: IXJSONValue) throws -> IXCodexToolCall? {
        guard let object = item.objectValue else { return nil }
        let function = object["function"]?.objectValue
        guard object["status"] == nil || object["status"]?.stringValue == "completed",
              let id = object["call_id"]?.stringValue
                ?? object["tool_call_id"]?.stringValue
                ?? object["id"]?.stringValue,
              !id.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              let name = object["name"]?.stringValue ?? function?["name"]?.stringValue,
              !name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              let raw = object["input"] ?? object["arguments"] ?? function?["arguments"] else {
            throw IXCodexError.malformedToolCall("ChatGPT returned an unfinished tool call.")
        }
        let kind: IXCodexToolCallKind =
            object["type"]?.stringValue == "custom_tool_call"
                ? .custom
                : .function
        let arguments: IXJSONValue
        if let value = raw.stringValue, let data = value.data(using: .utf8) {
            if kind == .custom {
                arguments = (try? IXJSONValue.decode(data)) ?? .object([
                    "raw": .string(value),
                ])
            } else {
                do {
                    arguments = try IXJSONValue.decode(data)
                } catch {
                    throw IXCodexError.malformedToolCall(
                        "ChatGPT returned malformed JSON arguments for \(name)."
                    )
                }
            }
        } else {
            arguments = raw
        }
        guard kind == .custom || arguments.objectValue != nil else {
            throw IXCodexError.malformedToolCall("ChatGPT returned invalid function arguments.")
        }
        return IXCodexToolCall(
            id: id,
            name: name,
            arguments: arguments,
            kind: kind
        )
    }

    private func responseError(_ response: IXHTTPResponse) -> IXCodexError {
        let fallback = String(data: response.body, encoding: .utf8) ?? "Unknown error"
        let value = try? IXJSONValue.decode(response.body)
        let message = value?["error"]?["message"]?.stringValue
            ?? value?["detail"]?.stringValue
            ?? value?["message"]?.stringValue
            ?? fallback
        return .requestFailed(status: response.statusCode, message: message)
    }
}

private extension Array where Element: Hashable {
    func uniqued() -> [Element] {
        var seen = Set<Element>()
        return filter { seen.insert($0).inserted }
    }
}

private extension Array where Element == IXCodexToolCall {
    func uniquedByID() -> [IXCodexToolCall] {
        var ids = Set<String>()
        return filter { ids.insert($0.id).inserted }
    }
}
