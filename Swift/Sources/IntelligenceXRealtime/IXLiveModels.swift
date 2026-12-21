import Foundation
import IntelligenceXCodex

/// GPT-Live model identifiers served by OpenAI's Live API (`/v1/live/sessions`).
///
/// GPT-Live is a separate full-duplex API from Realtime (`/v1/realtime`): it has
/// its own session shape, events and tool delegation, so its models are not
/// interchangeable with `IXRealtimeSessionOptions.model`.
public enum IXLiveModel {
    /// Full-duplex voice with live video input.
    public static let gptLive1_2 = "gpt-live-1.2"

    /// Full-duplex voice without video input.
    public static let gptLive1_1 = "gpt-live-1.1"

    public static let defaultModel = gptLive1_2

    /// Models that accept a WebRTC video track alongside microphone audio.
    public static let videoInputModels: Set<String> = [gptLive1_2]

    public static func supportsVideoInput(_ model: String) -> Bool {
        videoInputModels.contains(model)
    }
}

/// How readily GPT-Live starts speaking after the user pauses.
public enum IXLiveSpeechEagerness: String, Sendable, Equatable {
    case low
    case medium
    case high
}

/// Where GPT-Live sends work it cannot answer by itself.
public enum IXLiveDelegation: Sendable, Equatable {
    /// The app receives `session.delegation.created` and answers with
    /// commentary or thinking for that delegation ID. GPT-Live does not send
    /// camera frames to the app in this mode.
    case client

    /// OpenAI runs a Responses model for each delegation. Function tools are
    /// still executed by the app through `response.event` items; GPT-Live-1.2
    /// can attach sampled camera frames to the delegated request.
    case responses(IXLiveResponsesDelegation)
}

public struct IXLiveResponsesDelegation: Sendable, Equatable {
    public var model: String
    public var instructions: String?
    public var toolChoice: String
    public var parallelToolCalls: Bool?
    public var includesInputAudio: Bool?

    public init(
        model: String,
        instructions: String? = nil,
        toolChoice: String = "auto",
        parallelToolCalls: Bool? = nil,
        includesInputAudio: Bool? = nil
    ) {
        self.model = model
        self.instructions = instructions
        self.toolChoice = toolChoice
        self.parallelToolCalls = parallelToolCalls
        self.includesInputAudio = includesInputAudio
    }
}

/// An output voice for a GPT-Live session: a built-in voice name or a custom
/// voice ID. String literals create built-in voices, so `"marin"` works.
public enum IXLiveVoice: Sendable, Equatable, Hashable, ExpressibleByStringLiteral {
    case builtIn(String)
    case custom(id: String)

    public init(stringLiteral value: String) {
        self = .builtIn(value)
    }

    /// The service default.
    public static let defaultVoice = marin

    public static let aabha = IXLiveVoice.builtIn("aabha")
    public static let alloy = IXLiveVoice.builtIn("alloy")
    public static let ash = IXLiveVoice.builtIn("ash")
    public static let bailin = IXLiveVoice.builtIn("bailin")
    public static let ballad = IXLiveVoice.builtIn("ballad")
    public static let beacon = IXLiveVoice.builtIn("beacon")
    public static let bossa = IXLiveVoice.builtIn("bossa")
    public static let brise = IXLiveVoice.builtIn("brise")
    public static let calandria = IXLiveVoice.builtIn("calandria")
    public static let cedar = IXLiveVoice.builtIn("cedar")
    public static let cinder = IXLiveVoice.builtIn("cinder")
    public static let compas = IXLiveVoice.builtIn("compas")
    public static let coral = IXLiveVoice.builtIn("coral")
    public static let delta = IXLiveVoice.builtIn("delta")
    public static let destello = IXLiveVoice.builtIn("destello")
    public static let echo = IXLiveVoice.builtIn("echo")
    public static let flitz = IXLiveVoice.builtIn("flitz")
    public static let gleam = IXLiveVoice.builtIn("gleam")
    public static let halo = IXLiveVoice.builtIn("halo")
    public static let harema = IXLiveVoice.builtIn("harema")
    public static let hornero = IXLiveVoice.builtIn("hornero")
    public static let juni = IXLiveVoice.builtIn("juni")
    public static let lino = IXLiveVoice.builtIn("lino")
    public static let luciernaga = IXLiveVoice.builtIn("luciernaga")
    public static let marin = IXLiveVoice.builtIn("marin")
    public static let meridian = IXLiveVoice.builtIn("meridian")
    public static let nader = IXLiveVoice.builtIn("nader")
    public static let nira = IXLiveVoice.builtIn("nira")
    public static let noeul = IXLiveVoice.builtIn("noeul")
    public static let nuri = IXLiveVoice.builtIn("nuri")
    public static let orkun = IXLiveVoice.builtIn("orkun")
    public static let pearl = IXLiveVoice.builtIn("pearl")
    public static let quartz = IXLiveVoice.builtIn("quartz")
    public static let ripple = IXLiveVoice.builtIn("ripple")
    public static let sage = IXLiveVoice.builtIn("sage")
    public static let sandeul = IXLiveVoice.builtIn("sandeul")
    public static let senda = IXLiveVoice.builtIn("senda")
    public static let shida = IXLiveVoice.builtIn("shida")
    public static let shimmer = IXLiveVoice.builtIn("shimmer")
    public static let sillage = IXLiveVoice.builtIn("sillage")
    public static let stone = IXLiveVoice.builtIn("stone")
    public static let tanyang = IXLiveVoice.builtIn("tanyang")
    public static let tempo = IXLiveVoice.builtIn("tempo")
    public static let verse = IXLiveVoice.builtIn("verse")
    public static let vesper = IXLiveVoice.builtIn("vesper")
    public static let willow = IXLiveVoice.builtIn("willow")
    public static let yaz = IXLiveVoice.builtIn("yaz")
    public static let yomna = IXLiveVoice.builtIn("yomna")

    /// Built-in voice names in the Live API session schema.
    public static let builtInVoices: [IXLiveVoice] = [
        .aabha,
        .alloy,
        .ash,
        .bailin,
        .ballad,
        .beacon,
        .bossa,
        .brise,
        .calandria,
        .cedar,
        .cinder,
        .compas,
        .coral,
        .delta,
        .destello,
        .echo,
        .flitz,
        .gleam,
        .halo,
        .harema,
        .hornero,
        .juni,
        .lino,
        .luciernaga,
        .marin,
        .meridian,
        .nader,
        .nira,
        .noeul,
        .nuri,
        .orkun,
        .pearl,
        .quartz,
        .ripple,
        .sage,
        .sandeul,
        .senda,
        .shida,
        .shimmer,
        .sillage,
        .stone,
        .tanyang,
        .tempo,
        .verse,
        .vesper,
        .willow,
        .yaz,
        .yomna,
    ]

    /// Voices added with GPT-Live-1.2: Mandarin (tanyang, bailin), Spanish from
    /// Spain (senda, lino), Turkish (yaz, orkun), Korean (sandeul), Indian
    /// English (aabha) and Egyptian Arabic (yomna, nader).
    public static let addedInGPTLive1_2: [IXLiveVoice] = [
        .tanyang,
        .bailin,
        .senda,
        .lino,
        .yaz,
        .orkun,
        .sandeul,
        .aabha,
        .yomna,
        .nader,
    ]

    var sessionValue: IXJSONValue {
        switch self {
        case .builtIn(let name): .string(name)
        case .custom(let id): .object(["id": .string(id)])
        }
    }
}

/// Session settings sent when a GPT-Live WebRTC session starts. The model,
/// instructions and voice cannot change after `session.started`.
public struct IXLiveSessionOptions: Sendable, Equatable {
    public var model: String
    public var instructions: String
    public var voice: IXLiveVoice?
    public var speechEagerness: IXLiveSpeechEagerness?
    public var delegation: IXLiveDelegation?
    public var store: Bool?

    /// Adds a send-only video transceiver to the WebRTC offer so the camera
    /// can be switched on and off during the call without renegotiation.
    public var sendsVideo: Bool

    public init(
        model: String = IXLiveModel.defaultModel,
        instructions: String,
        voice: IXLiveVoice? = .defaultVoice,
        speechEagerness: IXLiveSpeechEagerness? = nil,
        delegation: IXLiveDelegation? = nil,
        store: Bool? = nil,
        sendsVideo: Bool = false
    ) {
        self.model = model
        self.instructions = instructions
        self.voice = voice
        self.speechEagerness = speechEagerness
        self.delegation = delegation
        self.store = store
        self.sendsVideo = sendsVideo
    }

    func sessionConfiguration(
        tools: [IXCodexToolDefinition] = []
    ) -> [String: IXJSONValue] {
        var configuration: [String: IXJSONValue] = [
            "model": .string(model),
            "instructions": .string(instructions),
        ]
        if let voice {
            configuration["audio"] = .object([
                "output": .object(["voice": voice.sessionValue]),
            ])
        }
        if let speechEagerness {
            configuration["speech_eagerness"] = .string(speechEagerness.rawValue)
        }
        if let store {
            configuration["store"] = .bool(store)
        }
        switch delegation {
        case nil:
            break
        case .client:
            configuration["delegation"] = .object(["type": .string("client")])
        case .responses(let responses):
            var settings: [String: IXJSONValue] = [
                "model": .string(responses.model),
                "tool_choice": .string(tools.isEmpty ? "none" : responses.toolChoice),
                "tools": .array(tools.map(\.liveDefinition)),
            ]
            if let instructions = responses.instructions {
                settings["instructions"] = .string(instructions)
            }
            if let parallelToolCalls = responses.parallelToolCalls {
                settings["parallel_tool_calls"] = .bool(parallelToolCalls)
            }
            if let includesInputAudio = responses.includesInputAudio {
                settings["include_input_audio"] = .bool(includesInputAudio)
            }
            configuration["delegation"] = .object([
                "type": .string("responses"),
                "responses": .object(settings),
            ])
        }
        return configuration
    }
}

/// Builds and reads the body of `POST /v1/live/sessions` for WebRTC.
public enum IXLiveSessionRequest {
    public static func body(
        options: IXLiveSessionOptions,
        tools: [IXCodexToolDefinition] = [],
        offer: String
    ) -> IXJSONValue {
        .object([
            "session": .object(options.sessionConfiguration(tools: tools)),
            "transport": .object([
                "type": .string("webrtc"),
                "sdp": .string(offer),
            ]),
        ])
    }

    /// Checks an SDP offer against the session options before it is sent.
    /// Live accepts video only as an `m=video` section in the offer.
    public static func validate(offer: String, options: IXLiveSessionOptions) throws {
        let hasVideo = offer.components(separatedBy: .newlines)
            .contains { $0.hasPrefix("m=video") }
        if options.sendsVideo {
            guard IXLiveModel.supportsVideoInput(options.model) else {
                throw IXCodexError.invalidResponse(
                    "\(options.model) does not accept video input; use \(IXLiveModel.gptLive1_2)"
                )
            }
            guard hasVideo else {
                throw IXCodexError.invalidResponse("Live SDP offer has no video section")
            }
        }
    }
}

/// The server's answer to a Live WebRTC session request.
public struct IXLiveSessionAnswer: Sendable, Equatable {
    /// Opaque Live session ID such as `live_...`.
    public let sessionID: String?
    public let sdp: String

    public init(sessionID: String?, sdp: String) {
        self.sessionID = sessionID
        self.sdp = sdp
    }

    public init(data: Data) throws {
        let value = try IXJSONValue.decode(data)
        guard let sdp = value["transport"]?["sdp"]?.stringValue, !sdp.isEmpty else {
            throw IXCodexError.invalidResponse("Live session answer has no SDP")
        }
        self.init(sessionID: value["session"]?["id"]?.stringValue, sdp: sdp)
    }
}

/// Why a Live session ended, as reported by `session.closed`.
public enum IXLiveCloseReason: Sendable, Equatable {
    case closeRequested
    case expired
    case content
    case remoteHangup
    case connectionLost
    case other(String)

    init(_ rawValue: String) {
        switch rawValue {
        case "close_requested": self = .closeRequested
        case "expired": self = .expired
        case "content": self = .content
        case "remote_hangup": self = .remoteHangup
        case "connection_lost": self = .connectionLost
        default: self = .other(rawValue)
        }
    }
}

/// GPT-Live server events decoded into typed semantics. Nested Responses
/// events from Responses delegation arrive as `.response`.
public enum IXLiveServerEvent: Sendable, Equatable {
    case sessionStarted(sessionID: String?, model: String?)
    case sessionUpdated
    case sessionClosed(reason: IXLiveCloseReason)
    case inputTranscriptDelta(String)
    case outputTranscriptDelta(String)
    case delegationCreated(delegationID: String, target: String?)
    case response(delegationID: String?, event: IXRealtimeEvent)
    case functionCallCompleted(
        delegationID: String?,
        callID: String,
        name: String,
        arguments: IXJSONValue
    )
    case inputAudioMuted
    case inputAudioUnmuted
    case error(message: String, code: String?)
    case other(type: String)
}

public struct IXLiveEvent: Sendable, Equatable {
    public let type: String
    public let raw: IXJSONValue

    public init(data: Data) throws {
        let raw = try IXJSONValue.decode(data)
        guard let type = raw["type"]?.stringValue else {
            throw IXCodexError.invalidResponse("Live event has no type")
        }
        self.type = type
        self.raw = raw
    }

    /// Reads an event delivered by a WebRTC session's event handler.
    public init(_ event: IXRealtimeEvent) {
        self.type = event.type
        self.raw = event.raw
    }

    public var serverEvent: IXLiveServerEvent {
        switch type {
        case "session.started":
            return .sessionStarted(
                sessionID: raw["session"]?["id"]?.stringValue,
                model: raw["session"]?["model"]?.stringValue
            )
        case "session.updated":
            return .sessionUpdated
        case "session.closed":
            return .sessionClosed(
                reason: IXLiveCloseReason(raw["reason"]?.stringValue ?? "")
            )
        case "session.input_transcript.delta":
            if let delta = raw["delta"]?.stringValue {
                return .inputTranscriptDelta(delta)
            }
        case "session.output_transcript.delta":
            if let delta = raw["delta"]?.stringValue {
                return .outputTranscriptDelta(delta)
            }
        case "session.delegation.created":
            if let delegationID = raw["delegation"]?["id"]?.stringValue {
                return .delegationCreated(
                    delegationID: delegationID,
                    target: raw["delegation"]?["target"]?.stringValue
                )
            }
        case "session.input_audio.muted":
            return .inputAudioMuted
        case "session.input_audio.unmuted":
            return .inputAudioUnmuted
        case "response.event":
            return responseEvent
        case "error":
            return .error(
                message: raw["error"]?["message"]?.stringValue
                    ?? raw["message"]?.stringValue
                    ?? "Unknown GPT-Live error",
                code: raw["error"]?["code"]?.stringValue
            )
        default:
            break
        }
        return .other(type: type)
    }

    private var responseEvent: IXLiveServerEvent {
        let delegationID = raw["delegation_id"]?.stringValue
        guard let nested = raw["event"],
              let data = try? nested.encodedData(),
              let event = try? IXRealtimeEvent(data: data) else {
            return .other(type: type)
        }
        if event.type == "response.output_item.done",
           let item = event.raw["item"],
           item["type"]?.stringValue == "function_call",
           let callID = item["call_id"]?.stringValue,
           let name = item["name"]?.stringValue {
            let rawArguments = item["arguments"]?.stringValue ?? "{}"
            guard let argumentData = rawArguments.data(using: .utf8),
                  let arguments = try? IXJSONValue.decode(argumentData) else {
                return .error(
                    message: "GPT-Live returned malformed arguments for \(name); the tool was not executed.",
                    code: nil
                )
            }
            return .functionCallCompleted(
                delegationID: delegationID,
                callID: callID,
                name: name,
                arguments: arguments
            )
        }
        return .response(delegationID: delegationID, event: event)
    }
}

/// Client events sent over the Live `oai-events` data channel.
public enum IXLiveClientEvent {
    public static let close: IXJSONValue = .object([
        "type": .string("session.close"),
    ])

    public static let muteInputAudio: IXJSONValue = .object([
        "type": .string("session.input_audio.mute"),
    ])

    public static let unmuteInputAudio: IXJSONValue = .object([
        "type": .string("session.input_audio.unmute"),
    ])

    /// Changes how the model behaves from now on, for example to say the
    /// camera was switched on. `delegationID` nil applies to the session.
    public static func appendInstructions(
        _ content: String,
        delegationID: String? = nil
    ) -> IXJSONValue {
        context("session.instructions.append", content, delegationID)
    }

    /// Adds silent context the model can use without reading it aloud.
    public static func appendThinking(
        _ content: String,
        delegationID: String? = nil
    ) -> IXJSONValue {
        context("session.thinking.append", content, delegationID)
    }

    /// Gives the model something to say, usually the answer to a client
    /// delegation.
    public static func appendCommentary(
        _ content: String,
        delegationID: String? = nil
    ) -> IXJSONValue {
        context("session.commentary.append", content, delegationID)
    }

    /// Returns a function result to Responses delegation. Follow it with
    /// `createResponse` so the delegated response continues.
    public static func toolResult(_ result: IXCodexToolResult) throws -> IXJSONValue {
        let data = try JSONEncoder().encode(result.output)
        let output = String(data: data, encoding: .utf8) ?? "{}"
        return .object([
            "type": .string("response.item.create"),
            "item": .object([
                "type": .string("function_call_output"),
                "call_id": .string(result.callID),
                "output": .string(output),
            ]),
        ])
    }

    public static let createResponse: IXJSONValue = .object([
        "type": .string("response.create"),
    ])

    private static func context(
        _ type: String,
        _ content: String,
        _ delegationID: String?
    ) -> IXJSONValue {
        .object([
            "type": .string(type),
            "content": .string(content),
            "delegation_id": delegationID.map(IXJSONValue.string) ?? .null,
        ])
    }
}

extension IXCodexToolDefinition {
    fileprivate var liveDefinition: IXJSONValue {
        .object([
            "type": .string("function"),
            "name": .string(name),
            "description": .string(description),
            "parameters": parameters,
            "strict": .bool(strict),
        ])
    }
}
