import CoreVideo
import Foundation
import IntelligenceXCodex
import IntelligenceXRealtime
import XCTest
@testable import IntelligenceXRealtimeWebRTC

final class IXLiveWebRTCVideoTests: XCTestCase {
    @MainActor
    func testLiveVideoSessionOffersSendOnlyVideoToLiveEndpoint() async throws {
        let recorder = LiveOfferRecorder()
        let session = IXRealtimeWebRTCSession(
            liveClient: Self.liveClient(recorder: recorder),
            options: .init(instructions: "Look around.", sendsVideo: true),
            onEvent: { _ in }
        )

        XCTAssertTrue(session.sendsVideo)
        do {
            try await session.connect()
            XCTFail("The recorded Live request is rejected")
        } catch IXCodexError.requestFailed(let status, _) {
            XCTAssertEqual(status, 503)
        }

        let recordedRequest = await recorder.request
        let request = try XCTUnwrap(recordedRequest)
        XCTAssertEqual(request.url?.path, "/v1/live/sessions")
        let body = try IXJSONValue.decode(try XCTUnwrap(request.httpBody))
        XCTAssertEqual(body["session"]?["model"]?.stringValue, IXLiveModel.gptLive1_2)
        let offer = try XCTUnwrap(body["transport"]?["sdp"]?.stringValue)
        let videoSection = try XCTUnwrap(
            offer.components(separatedBy: "m=").first { $0.hasPrefix("video") }
        )
        XCTAssertTrue(videoSection.contains("a=sendonly"), videoSection)
        XCTAssertTrue(videoSection.contains("H264"), videoSection)
        XCTAssertTrue(offer.contains("m=audio"))
        XCTAssertFalse(session.isVideoEnabled)
        XCTAssertNil(session.liveSessionID)
    }

    @MainActor
    func testAudioOnlyLiveSessionHasNoVideoSection() async throws {
        let recorder = LiveOfferRecorder()
        let session = IXRealtimeWebRTCSession(
            liveClient: Self.liveClient(recorder: recorder),
            options: .init(model: IXLiveModel.gptLive1_1, instructions: "Listen."),
            onEvent: { _ in }
        )

        _ = try? await session.connect()

        let recordedRequest = await recorder.request
        let body = try IXJSONValue.decode(try XCTUnwrap(recordedRequest?.httpBody))
        let offer = try XCTUnwrap(body["transport"]?["sdp"]?.stringValue)
        XCTAssertFalse(offer.contains("m=video"))
    }

    @MainActor
    func testVideoFramesNeedAVideoSession() throws {
        let session = IXRealtimeWebRTCSession(
            secret: .init(value: "test-secret", expiresAt: .distantFuture, model: "test-model"),
            onEvent: { _ in }
        )
        var pixelBuffer: CVPixelBuffer?
        CVPixelBufferCreate(nil, 16, 16, kCVPixelFormatType_32BGRA, nil, &pixelBuffer)

        XCTAssertThrowsError(
            try session.sendVideoFrame(XCTUnwrap(pixelBuffer), timestampNanoseconds: 0)
        )
        XCTAssertFalse(session.isVideoEnabled)
    }

    func testScreenFramesKeepTheirAspectRatio() {
        XCTAssertTrue(
            IXRealtimeVideoFrameSink.scaledSize(width: 1179, height: 2556, maximumDimension: 1280)
                == (590, 1280)
        )
        XCTAssertTrue(
            IXRealtimeVideoFrameSink.scaledSize(width: 2560, height: 1440, maximumDimension: 1280)
                == (1280, 720)
        )
        XCTAssertTrue(
            IXRealtimeVideoFrameSink.scaledSize(width: 640, height: 480, maximumDimension: 1280)
                == (640, 480)
        )
    }

    @MainActor
    func testStopVideoCancelsACaptureStartStillInProgress() async throws {
        let session = Self.secretSession()
        let gate = VideoTestGate()
        let cancelled = VideoTestFlag()
        let operation = session.beginVideoOperation()
        let start = Task { @MainActor in
            try await session.completeVideoStart(operation) {
                await gate.wait()
            } cancel: {
                await cancelled.set()
            }
        }
        await gate.waitUntilStarted()

        await session.stopVideo()
        await gate.release()

        do {
            try await start.value
            XCTFail("A capture that finishes starting after stopVideo must not keep running")
        } catch is CancellationError {
        }
        let wasCancelled = await cancelled.value
        XCTAssertTrue(wasCancelled)
    }

    @MainActor
    func testNewerStartSupersedesAPendingStart() async throws {
        let session = Self.secretSession()
        let gate = VideoTestGate()
        let cancelled = VideoTestFlag()
        let first = session.beginVideoOperation()
        let start = Task { @MainActor in
            try await session.completeVideoStart(first) {
                await gate.wait()
            } cancel: {
                await cancelled.set()
            }
        }
        await gate.waitUntilStarted()

        let second = session.beginVideoOperation()
        await gate.release()

        do {
            try await start.value
            XCTFail("An older start must not win over a newer one")
        } catch is CancellationError {
        }
        let wasCancelled = await cancelled.value
        XCTAssertTrue(wasCancelled)
        XCTAssertNoThrow(try session.validateVideoOperation(second))
    }

    @MainActor
    func testStaleStopVideoLeavesAReplacementScreenCaptureRunning() async {
        let session = Self.secretSession()
        let cameraGate = VideoTestGate()
        let screenStopped = VideoTestFlag()
        session.cameraStopOverride = { await cameraGate.wait() }
        session.screenStopOverride = { await screenStopped.set() }
        let stop = Task { @MainActor in await session.stopVideo() }
        await cameraGate.waitUntilStarted()

        session.disconnect()
        session.isCapturingScreen = true
        await cameraGate.release()
        await stop.value

        XCTAssertTrue(session.isCapturingScreen)
        let wasStopped = await screenStopped.value
        XCTAssertFalse(wasStopped)
    }

    @MainActor
    private static func secretSession() -> IXRealtimeWebRTCSession {
        IXRealtimeWebRTCSession(
            secret: .init(value: "test-secret", expiresAt: .distantFuture, model: "test-model"),
            onEvent: { _ in }
        )
    }

    private static func liveClient(recorder: LiveOfferRecorder) -> IXLiveClient {
        IXLiveClient(
            authSession: IXCodexAuthSession(
                credentialStore: IXMemoryCodexCredentialStore(bundle: .init(
                    accessToken: "oauth-access",
                    refreshToken: "refresh",
                    expiresAt: .distantFuture,
                    accountID: nil
                ))
            ),
            httpClient: IXClosureHTTPClient { request in
                await recorder.record(request)
                return IXHTTPResponse(statusCode: 503)
            }
        )
    }
}

private actor LiveOfferRecorder {
    private(set) var request: URLRequest?

    func record(_ request: URLRequest) {
        self.request = request
    }
}

private actor VideoTestGate {
    private var started = false
    private var released = false
    private var startWaiters: [CheckedContinuation<Void, Never>] = []
    private var releaseWaiters: [CheckedContinuation<Void, Never>] = []

    func wait() async {
        started = true
        startWaiters.forEach { $0.resume() }
        startWaiters.removeAll()
        guard !released else { return }
        await withCheckedContinuation { releaseWaiters.append($0) }
    }

    func waitUntilStarted() async {
        guard !started else { return }
        await withCheckedContinuation { startWaiters.append($0) }
    }

    func release() {
        released = true
        releaseWaiters.forEach { $0.resume() }
        releaseWaiters.removeAll()
    }
}

private actor VideoTestFlag {
    private(set) var value = false

    func set() {
        value = true
    }
}
