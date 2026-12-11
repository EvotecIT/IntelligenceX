import Foundation

public struct IXCodexReasoningEffort: RawRepresentable, Codable, Sendable, Hashable, Identifiable {
    public let rawValue: String

    public init?(rawValue: String) {
        let value = rawValue.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !value.isEmpty else { return nil }
        self.rawValue = value
    }

    public var id: String { rawValue }

    public var displayName: String {
        switch rawValue {
        case "none": "None"
        case "minimal": "Minimal"
        case "low": "Low"
        case "medium": "Medium"
        case "high": "High"
        case "xhigh": "Extra High"
        case "max": "Maximum"
        case "ultra": "Ultra"
        default: rawValue.replacingOccurrences(of: "_", with: " ").capitalized
        }
    }

    public static let none = Self(rawValue: "none")!
    public static let minimal = Self(rawValue: "minimal")!
    public static let low = Self(rawValue: "low")!
    public static let medium = Self(rawValue: "medium")!
    public static let high = Self(rawValue: "high")!
    public static let xhigh = Self(rawValue: "xhigh")!
    public static let max = Self(rawValue: "max")!
    public static let ultra = Self(rawValue: "ultra")!
    public static let persistent = Self(rawValue: "persistent")!
}

public struct IXCodexReasoningOption: Sendable, Equatable, Identifiable {
    public let effort: IXCodexReasoningEffort
    public let description: String?

    public var id: String { effort.id }

    public init(effort: IXCodexReasoningEffort, description: String? = nil) {
        self.effort = effort
        self.description = description
    }
}

public enum IXImageDetail: String, Codable, Sendable {
    case low
    case high
    case auto
}

public enum IXCodexInput: Sendable, Equatable {
    case text(String)
    case image(data: Data, mimeType: String, detail: IXImageDetail)
}

public enum IXCodexTranscriptRole: String, Codable, Sendable, Equatable {
    case user
    case assistant
}

public struct IXCodexTranscriptMessage: Codable, Sendable, Equatable {
    public let role: IXCodexTranscriptRole
    public let text: String
    public let images: [IXCodexImage]

    public init(
        role: IXCodexTranscriptRole,
        text: String,
        images: [IXCodexImage] = []
    ) {
        self.role = role
        self.text = text
        self.images = images
    }

    private enum CodingKeys: String, CodingKey {
        case role
        case text
        case images
    }

    public init(from decoder: any Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        role = try container.decode(IXCodexTranscriptRole.self, forKey: .role)
        text = try container.decode(String.self, forKey: .text)
        images = try container.decodeIfPresent(
            [IXCodexImage].self,
            forKey: .images
        ) ?? []
    }
}

public struct IXCodexToolDefinition: Sendable, Equatable {
    public let name: String
    public let description: String
    public let parameters: IXJSONValue
    public let requiresConfirmation: Bool
    public let strict: Bool

    public init(
        name: String,
        description: String,
        parameters: IXJSONValue,
        requiresConfirmation: Bool = false,
        strict: Bool = false
    ) {
        self.name = name
        self.description = description
        self.parameters = parameters
        self.requiresConfirmation = requiresConfirmation
        self.strict = strict
    }
}

/// Product-owned approval for the exact tool calls IX is about to execute.
/// Definitions marked `requiresConfirmation` fail closed when this handler is
/// absent, so safety metadata cannot silently become documentation-only.
public typealias IXCodexToolApprovalHandler = @Sendable (
    [IXCodexToolCall],
    [IXCodexToolDefinition]
) async throws -> Bool

/// Product-owned selection of the tools offered after one completed tool
/// round. The returned definitions must be an unchanged subset of
/// `availableTools`. This lets a product remove capabilities that are no
/// longer relevant without duplicating IX's conversation loop.
public typealias IXCodexContinuationToolProvider = @Sendable (
    _ calls: [IXCodexToolCall],
    _ results: [IXCodexToolResult],
    _ availableTools: [IXCodexToolDefinition]
) async throws -> [IXCodexToolDefinition]

/// Product-owned local completion after a finished tool round. Returning
/// non-empty text commits the assistant reply to conversation history and
/// skips the next hosted response. This is useful when the product already
/// has an authoritative, user-facing result for a completed side effect.
public typealias IXCodexToolRoundCompletionProvider = @Sendable (
    _ calls: [IXCodexToolCall],
    _ results: [IXCodexToolResult]
) async throws -> String?

public typealias IXCodexTextDeltaHandler = @Sendable (String) async -> Void

public struct IXCodexImageGenerationOptions: Sendable, Equatable {
    public var quality: String?
    public var size: String?
    public var outputFormat: String?
    public var background: String?

    public init(
        quality: String? = nil,
        size: String? = nil,
        outputFormat: String? = nil,
        background: String? = nil
    ) {
        self.quality = quality
        self.size = size
        self.outputFormat = outputFormat
        self.background = background
    }
}

public enum IXCodexToolCallKind: String, Sendable, Equatable {
    case function
    case custom
}

public struct IXCodexToolCall: Sendable, Equatable, Identifiable {
    public let id: String
    public let name: String
    public let arguments: IXJSONValue
    public let kind: IXCodexToolCallKind

    public init(
        id: String,
        name: String,
        arguments: IXJSONValue,
        kind: IXCodexToolCallKind = .function
    ) {
        self.id = id
        self.name = name
        self.arguments = arguments
        self.kind = kind
    }
}

public struct IXCodexToolResult: Sendable, Equatable {
    public let callID: String
    public let output: IXJSONValue

    public init(callID: String, output: IXJSONValue) {
        self.callID = callID
        self.output = output
    }

    public static func success(callID: String, message: String, data: IXJSONValue? = nil) -> Self {
        var object: [String: IXJSONValue] = [
            "ok": .bool(true),
            "message": .string(message),
        ]
        if let data { object["data"] = data }
        return Self(callID: callID, output: .object(object))
    }

    public static func failure(callID: String, message: String) -> Self {
        Self(callID: callID, output: .object([
            "ok": .bool(false),
            "error": .string(message),
        ]))
    }
}

public struct IXCodexImage: Codable, Sendable, Equatable, Identifiable {
    public let id: String
    public let data: Data
    public let mimeType: String
    public let revisedPrompt: String?

    public init(id: String = UUID().uuidString, data: Data, mimeType: String, revisedPrompt: String? = nil) {
        self.id = id
        self.data = data
        self.mimeType = mimeType
        self.revisedPrompt = revisedPrompt
    }
}

public struct IXCodexUsage: Sendable, Equatable {
    public let inputTokens: Int
    public let outputTokens: Int
    public let reasoningTokens: Int
    public let totalTokens: Int
    /// Input tokens served from the provider's prompt cache
    /// (`usage.input_tokens_details.cached_tokens`). Already included in
    /// `inputTokens`; zero when the provider omitted the detail.
    public let cachedInputTokens: Int

    public init(
        inputTokens: Int,
        outputTokens: Int,
        reasoningTokens: Int,
        totalTokens: Int,
        cachedInputTokens: Int = 0
    ) {
        self.inputTokens = inputTokens
        self.outputTokens = outputTokens
        self.reasoningTokens = reasoningTokens
        self.totalTokens = totalTokens
        self.cachedInputTokens = cachedInputTokens
    }

    func adding(_ other: IXCodexUsage) -> IXCodexUsage {
        IXCodexUsage(
            inputTokens: inputTokens + other.inputTokens,
            outputTokens: outputTokens + other.outputTokens,
            reasoningTokens: reasoningTokens + other.reasoningTokens,
            totalTokens: totalTokens + other.totalTokens,
            cachedInputTokens: cachedInputTokens + other.cachedInputTokens
        )
    }
}

public struct IXCodexTurn: Sendable, Equatable {
    public let responseID: String?
    /// Processing tier reported by the server; nil when omitted.
    public let serviceTier: String?
    public let status: String
    public let text: String
    public let toolCalls: [IXCodexToolCall]
    public let images: [IXCodexImage]
    public let citations: [IXCodexCitation]
    public let webSearchActivities: [IXCodexWebSearchActivity]
    public let usage: IXCodexUsage?
    let replayItems: [IXJSONValue]

    public init(
        responseID: String? = nil,
        serviceTier: String? = nil,
        status: String = "completed",
        text: String,
        toolCalls: [IXCodexToolCall] = [],
        images: [IXCodexImage] = [],
        citations: [IXCodexCitation] = [],
        webSearchActivities: [IXCodexWebSearchActivity] = [],
        usage: IXCodexUsage? = nil
    ) {
        self.responseID = responseID
        self.serviceTier = serviceTier
        self.status = status
        self.text = text
        self.toolCalls = toolCalls
        self.images = images
        self.citations = citations
        self.webSearchActivities = webSearchActivities
        self.usage = usage
        self.replayItems = []
    }

    init(
        responseID: String?,
        serviceTier: String?,
        status: String,
        text: String,
        toolCalls: [IXCodexToolCall],
        images: [IXCodexImage],
        citations: [IXCodexCitation],
        webSearchActivities: [IXCodexWebSearchActivity],
        usage: IXCodexUsage?,
        replayItems: [IXJSONValue]
    ) {
        self.responseID = responseID
        self.serviceTier = serviceTier
        self.status = status
        self.text = text
        self.toolCalls = toolCalls
        self.images = images
        self.citations = citations
        self.webSearchActivities = webSearchActivities
        self.usage = usage
        self.replayItems = replayItems
    }
}

public struct IXCodexRunResult: Sendable, Equatable {
    /// Distinct server-reported tiers across Responses calls in this run.
    public let serviceTiers: [String]
    public let turn: IXCodexTurn
    public let toolCalls: [IXCodexToolCall]
    public let usage: IXCodexUsage?

    public init(
        turn: IXCodexTurn,
        toolCalls: [IXCodexToolCall],
        usage: IXCodexUsage? = nil,
        serviceTiers: [String] = []
    ) {
        self.serviceTiers = serviceTiers
        self.turn = turn
        self.toolCalls = toolCalls
        self.usage = usage
    }
}

/// Executes model-requested tools.
///
/// Implementations that can change external state must treat `call.id` as an
/// idempotency key and replay the original result when that ID is received
/// again. A conversation can be reset while an awaited side effect completes,
/// so conversation history alone is not an exactly-once boundary.
public protocol IXCodexToolExecuting: Sendable {
    func execute(_ call: IXCodexToolCall) async -> IXCodexToolResult
    func execute(_ calls: [IXCodexToolCall]) async -> [IXCodexToolResult]
}

public extension IXCodexToolExecuting {
    func execute(_ calls: [IXCodexToolCall]) async -> [IXCodexToolResult] {
        var results: [IXCodexToolResult] = []
        results.reserveCapacity(calls.count)
        for call in calls {
            results.append(await execute(call))
        }
        return results
    }
}

public struct IXClosureCodexToolExecutor: IXCodexToolExecuting {
    private let handler: @Sendable (IXCodexToolCall) async -> IXCodexToolResult

    public init(handler: @escaping @Sendable (IXCodexToolCall) async -> IXCodexToolResult) {
        self.handler = handler
    }

    public func execute(_ call: IXCodexToolCall) async -> IXCodexToolResult {
        await handler(call)
    }
}

public struct IXCodexModel: Sendable, Equatable, Identifiable {
    public let id: String
    public let displayName: String
    public let description: String?
    public let supportedReasoningEfforts: [IXCodexReasoningOption]
    public let defaultReasoningEffort: IXCodexReasoningEffort?
    /// Nil means the catalog did not declare supported inputs.
    public let inputModalities: [String]?
    public let serviceTiers: [IXCodexServiceTierOption]
    public let supportsTextVerbosity: Bool?
    public let supportsReasoningSummaryParameter: Bool?

    public var supportsImageInput: Bool? {
        inputModalities.map { $0.contains("image") }
    }

    public init(
        id: String,
        displayName: String? = nil,
        description: String? = nil,
        supportedReasoningEfforts: [IXCodexReasoningOption] = [],
        defaultReasoningEffort: IXCodexReasoningEffort? = nil,
        inputModalities: [String]? = nil,
        serviceTiers: [IXCodexServiceTierOption] = [],
        supportsTextVerbosity: Bool? = nil,
        supportsReasoningSummaryParameter: Bool? = nil
    ) {
        self.id = id
        self.displayName = displayName ?? id
        self.description = description
        self.supportedReasoningEfforts = supportedReasoningEfforts
        self.defaultReasoningEffort = defaultReasoningEffort
        self.inputModalities = inputModalities
        self.serviceTiers = serviceTiers
        self.supportsTextVerbosity = supportsTextVerbosity
        self.supportsReasoningSummaryParameter = supportsReasoningSummaryParameter
    }
}
