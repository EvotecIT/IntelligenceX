import Foundation
import IntelligenceXCodex
@testable import IntelligenceXRealtime
import XCTest

final class IXLiveClientTests: XCTestCase {
    private static let videoOffer = "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n"
    private static let audioOffer = "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\n"

    func testSessionRequestCarriesModelOfferAndAccountHeaders() async throws {
        let recorder = LiveRequestRecorder()
        let client = IXLiveClient(
            authSession: Self.authSession(),
            httpClient: IXClosureHTTPClient { request in
                await recorder.record(request)
                return Self.json(201, [
                    "session": ["id": "live_123"],
                    "transport": ["type": "webrtc", "sdp": "answer-sdp"],
                ])
            },
            requestTimeoutInterval: 7
        )

        let answer = try await client.createSession(
            options: .init(
                instructions: "Help with the home.",
                speechEagerness: .low,
                delegation: .responses(.init(model: "gpt-6-luna")),
                sendsVideo: true
            ),
            tools: [Self.homeStateTool],
            offer: Self.videoOffer
        )

        XCTAssertEqual(answer, IXLiveSessionAnswer(sessionID: "live_123", sdp: "answer-sdp"))
        let recordedRequest = await recorder.request
        let request = try XCTUnwrap(recordedRequest)
        XCTAssertEqual(request.url?.absoluteString, "https://api.openai.com/v1/live/sessions")
        XCTAssertEqual(request.value(forHTTPHeaderField: "Authorization"), "Bearer oauth-access")
        XCTAssertEqual(request.value(forHTTPHeaderField: "ChatGPT-Account-ID"), "account-1")
        XCTAssertEqual(request.value(forHTTPHeaderField: "Content-Type"), "application/json")
        let body = try IXJSONValue.decode(try XCTUnwrap(request.httpBody))
        XCTAssertEqual(body["session"]?["model"]?.stringValue, "gpt-live-1.2")
        XCTAssertEqual(body["session"]?["instructions"]?.stringValue, "Help with the home.")
        XCTAssertEqual(body["session"]?["audio"]?["output"]?["voice"]?.stringValue, "marin")
        XCTAssertEqual(body["session"]?["speech_eagerness"]?.stringValue, "low")
        XCTAssertNil(body["session"]?["video"])
        let delegation = body["session"]?["delegation"]
        XCTAssertEqual(delegation?["type"]?.stringValue, "responses")
        XCTAssertEqual(delegation?["responses"]?["model"]?.stringValue, "gpt-6-luna")
        XCTAssertEqual(delegation?["responses"]?["tool_choice"]?.stringValue, "auto")
        let tool = delegation?["responses"]?["tools"]?.arrayValue?.first
        XCTAssertEqual(tool?["type"]?.stringValue, "function")
        XCTAssertEqual(tool?["name"]?.stringValue, "get_home_state")
        XCTAssertEqual(tool?["strict"]?.boolValue, true)
        XCTAssertEqual(body["transport"]?["type"]?.stringValue, "webrtc")
        XCTAssertEqual(body["transport"]?["sdp"]?.stringValue, Self.videoOffer)
    }

    func testClientDelegationSendsOnlyItsType() {
        let configuration = IXLiveSessionOptions(
            model: IXLiveModel.gptLive1_1,
            instructions: "Be brief.",
            voice: nil,
            delegation: .client,
            store: false
        ).sessionConfiguration()

        XCTAssertEqual(configuration["model"]?.stringValue, "gpt-live-1.1")
        XCTAssertEqual(configuration["delegation"], .object(["type": .string("client")]))
        XCTAssertEqual(configuration["store"]?.boolValue, false)
        XCTAssertNil(configuration["audio"])
        XCTAssertNil(configuration["speech_eagerness"])
    }

    func testVoicesEncodeAsNamesOrCustomIDs() {
        let builtIn = IXLiveSessionOptions(instructions: "Hi.", voice: .sandeul)
            .sessionConfiguration()
        XCTAssertEqual(builtIn["audio"]?["output"]?["voice"], .string("sandeul"))

        let literal = IXLiveSessionOptions(instructions: "Hi.", voice: "aabha")
        XCTAssertEqual(literal.voice, .aabha)

        let custom = IXLiveSessionOptions(instructions: "Hi.", voice: .custom(id: "voice_123"))
            .sessionConfiguration()
        XCTAssertEqual(
            custom["audio"]?["output"]?["voice"],
            .object(["id": .string("voice_123")])
        )

        XCTAssertEqual(IXLiveSessionOptions(instructions: "Hi.").voice, .marin)
        XCTAssertEqual(IXLiveVoice.addedInGPTLive1_2.count, 10)
        XCTAssertTrue(Set(IXLiveVoice.addedInGPTLive1_2).isSubset(of: Set(IXLiveVoice.builtInVoices)))
    }

    func testVideoNeedsAVideoModelAndAVideoOffer() async throws {
        let client = IXLiveClient(
            authSession: Self.authSession(),
            httpClient: IXClosureHTTPClient { _ in
                XCTFail("An invalid video request must not be sent")
                return Self.json(500, [:])
            }
        )

        await assertInvalid(client, IXLiveSessionOptions(
            model: IXLiveModel.gptLive1_1,
            instructions: "Look.",
            sendsVideo: true
        ), offer: Self.videoOffer, containing: "does not accept video")
        await assertInvalid(client, IXLiveSessionOptions(
            instructions: "Look.",
            sendsVideo: true
        ), offer: Self.audioOffer, containing: "no video section")
    }

    func testReportsTheAPIErrorMessage() async throws {
        let attempts = LiveRequestRecorder()
        let client = IXLiveClient(
            authSession: Self.authSession(),
            httpClient: IXClosureHTTPClient { request in
                await attempts.record(request)
                return Self.json(403, ["error": ["message": "Live is not enabled"]])
            }
        )

        do {
            _ = try await client.createSession(
                options: .init(instructions: "Hello."),
                offer: Self.audioOffer
            )
            XCTFail("A rejected Live session must throw")
        } catch IXCodexError.requestFailed(let status, let message) {
            XCTAssertEqual(status, 403)
            XCTAssertEqual(message, "Live is not enabled")
        }
        let count = await attempts.count
        XCTAssertEqual(count, 1)
    }

    func testServerEventsDecodeIntoTypedSemantics() throws {
        XCTAssertEqual(
            try event(["type": "session.started", "session": ["id": "live_abc123", "model": "gpt-live-1.2"]]),
            .sessionStarted(sessionID: "live_abc123", model: "gpt-live-1.2")
        )
        XCTAssertEqual(
            try event(["type": "session.output_transcript.delta", "delta": "Hi", "start_ms": 0, "end_ms": 200]),
            .outputTranscriptDelta("Hi")
        )
        XCTAssertEqual(
            try event(["type": "session.input_transcript.delta", "delta": "What is"]),
            .inputTranscriptDelta("What is")
        )
        XCTAssertEqual(
            try event(["type": "session.delegation.created", "delegation": ["id": "item_1", "type": "delegation", "target": "client"]]),
            .delegationCreated(delegationID: "item_1", target: "client")
        )
        XCTAssertEqual(
            try event(["type": "session.closed", "reason": "remote_hangup"]),
            .sessionClosed(reason: .remoteHangup)
        )
        XCTAssertEqual(
            try event(["type": "error", "error": ["message": "Bad", "code": "immutable_field_update"]]),
            .error(message: "Bad", code: "immutable_field_update")
        )
        XCTAssertEqual(try event(["type": "session.thinking.appended"]), .other(type: "session.thinking.appended"))
    }

    func testDelegatedFunctionCallIsUnwrappedFromResponseEvent() throws {
        let decoded = try event([
            "type": "response.event",
            "delegation_id": "item_9",
            "event": [
                "type": "response.output_item.done",
                "item": [
                    "type": "function_call",
                    "call_id": "call_1",
                    "name": "set_light",
                    "arguments": "{\"on\":true}",
                ],
            ],
        ])

        XCTAssertEqual(decoded, .functionCallCompleted(
            delegationID: "item_9",
            callID: "call_1",
            name: "set_light",
            arguments: .object(["on": .bool(true)])
        ))
    }

    func testUnauthorizedRetryIsNotReplayedUnderAnotherAccount() async throws {
        let store = IXMemoryCodexCredentialStore(bundle: .init(
            accessToken: "account-a-token",
            refreshToken: "refresh-a",
            expiresAt: .distantFuture,
            accountID: "account-a"
        ))
        let attempts = LiveRequestRecorder()
        let client = IXLiveClient(
            authSession: IXCodexAuthSession(credentialStore: store),
            httpClient: IXClosureHTTPClient { request in
                await attempts.record(request)
                await store.save(.init(
                    accessToken: "account-b-token",
                    refreshToken: "refresh-b",
                    expiresAt: .distantFuture,
                    accountID: "account-b"
                ))
                return IXHTTPResponse(statusCode: 401)
            }
        )

        do {
            _ = try await client.createSession(
                options: .init(instructions: "Hello."),
                offer: Self.audioOffer
            )
            XCTFail("A request rejected for account A must not be replayed as account B")
        } catch is CancellationError {
        }
        let count = await attempts.count
        XCTAssertEqual(count, 1)
        let recorded = await attempts.request
        XCTAssertEqual(recorded?.value(forHTTPHeaderField: "Authorization"), "Bearer account-a-token")
    }

    func testCleartextEndpointIsRejectedBeforeCredentialsAreRead() async {
        let client = IXLiveClient(
            authSession: Self.authSession(),
            endpoint: URL(string: "http://example.test/v1/live/sessions")!,
            httpClient: IXClosureHTTPClient { _ in
                XCTFail("Credentials must not be sent without TLS")
                return Self.json(500, [:])
            }
        )

        await assertInvalid(
            client,
            IXLiveSessionOptions(instructions: "Hi."),
            offer: Self.audioOffer,
            containing: "HTTPS"
        )
    }

    func testMalformedDelegatedArgumentsDoNotRunTheTool() throws {
        let decoded = try event([
            "type": "response.event",
            "delegation_id": "item_9",
            "event": [
                "type": "response.output_item.done",
                "item": [
                    "type": "function_call",
                    "call_id": "call_1",
                    "name": "set_light",
                    "arguments": "{\"on\":tr",
                ],
            ],
        ])

        guard case .error(let message, _) = decoded else {
            return XCTFail("Expected an error, got \(decoded)")
        }
        XCTAssertTrue(message.contains("set_light"), message)
    }

    func testClientEventsMatchLiveProtocol() throws {
        XCTAssertEqual(
            IXLiveClientEvent.appendInstructions("The camera is on."),
            .object([
                "type": .string("session.instructions.append"),
                "content": .string("The camera is on."),
                "delegation_id": .null,
            ])
        )
        XCTAssertEqual(
            IXLiveClientEvent.appendCommentary("It is 21 degrees.", delegationID: "item_1")["delegation_id"],
            .string("item_1")
        )
        let result = try IXLiveClientEvent.toolResult(
            IXCodexToolResult(callID: "call_1", output: .object(["ok": .bool(true)]))
        )
        XCTAssertEqual(result["type"]?.stringValue, "response.item.create")
        XCTAssertEqual(result["item"]?["type"]?.stringValue, "function_call_output")
        XCTAssertEqual(result["item"]?["call_id"]?.stringValue, "call_1")
        XCTAssertEqual(result["item"]?["output"]?.stringValue, "{\"ok\":true}")
        XCTAssertEqual(IXLiveClientEvent.close["type"]?.stringValue, "session.close")
    }

    private func event(_ object: [String: Any]) throws -> IXLiveServerEvent {
        try IXLiveEvent(data: JSONSerialization.data(withJSONObject: object)).serverEvent
    }

    private func assertInvalid(
        _ client: IXLiveClient,
        _ options: IXLiveSessionOptions,
        offer: String,
        containing expected: String,
        file: StaticString = #filePath,
        line: UInt = #line
    ) async {
        do {
            _ = try await client.createSession(options: options, offer: offer)
            XCTFail("Expected an invalid video request", file: file, line: line)
        } catch IXCodexError.invalidResponse(let message) {
            XCTAssertTrue(message.contains(expected), message, file: file, line: line)
        } catch {
            XCTFail("Unexpected error \(error)", file: file, line: line)
        }
    }

    private static func authSession() -> IXCodexAuthSession {
        IXCodexAuthSession(
            credentialStore: IXMemoryCodexCredentialStore(bundle: .init(
                accessToken: "oauth-access",
                refreshToken: "refresh",
                expiresAt: .distantFuture,
                accountID: "account-1"
            ))
        )
    }

    private static let homeStateTool = IXCodexToolDefinition(
        name: "get_home_state",
        description: "Read normalized home state.",
        parameters: .object([
            "type": .string("object"),
            "properties": .object([:]),
            "required": .array([]),
            "additionalProperties": .bool(false),
        ]),
        strict: true
    )

    private static func json(_ statusCode: Int, _ object: Any) -> IXHTTPResponse {
        IXHTTPResponse(
            statusCode: statusCode,
            body: try! JSONSerialization.data(withJSONObject: object)
        )
    }
}

private actor LiveRequestRecorder {
    private(set) var request: URLRequest?
    private(set) var count = 0

    func record(_ request: URLRequest) {
        self.request = request
        count += 1
    }
}
