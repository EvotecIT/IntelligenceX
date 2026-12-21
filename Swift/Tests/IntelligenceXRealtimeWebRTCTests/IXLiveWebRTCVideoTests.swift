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
    func testNewerCameraStartWaitsForASupersededStartToStop() async throws {
        let session = Self.secretSession()
        let gate = VideoTestGate()
        let log = VideoTestLog()
        let first = session.beginVideoOperation()
        let older = Task { @MainActor in
            try await session.completeVideoStart(first) {
                await gate.wait()
            } cancel: {
                await log.append("stop older")
            }
        }
        await gate.waitUntilStarted()

        let second = session.beginVideoOperation()
        let newer = Task { @MainActor in
            await session.waitForPendingVideoStarts()
            try await session.completeVideoStart(second) {
                await log.append("start newer")
            } cancel: {
                await log.append("stop newer")
            }
        }
        await Task.yield()
        await gate.release()

        _ = try? await older.value
        try await newer.value
        let entries = await log.entries
        XCTAssertEqual(entries, ["stop older", "start newer"])
    }

    @MainActor
    func testScreenStartWaitsForTheDetachedScreenStop() async {
        let session = Self.secretSession()
        let gate = VideoTestGate()
        let log = VideoTestLog()
        session.screenStopOverride = {
            await gate.wait()
            await log.append("stop old capture")
        }
        await gate.release()
        session.isCapturingScreen = true
        session.disconnect()
        XCTAssertFalse(session.isCapturingScreen)

        let start = Task { @MainActor in
            await session.waitForScreenTeardown()
            await log.append("start new capture")
        }
        await start.value

        let entries = await log.entries
        XCTAssertEqual(entries, ["stop old capture", "start new capture"])
    }

    @MainActor
    func testRepeatedScreenStartKeepsTheRunningCapture() async throws {
        let session = Self.secretSession()
        session.isCapturingScreen = true

        try await session.startScreenVideo()

        XCTAssertTrue(session.isCapturingScreen)
    }

    @MainActor
    func testRepeatedScreenStartJoinsAStartStillInProgress() async throws {
        let session = Self.secretSession()
        let gate = VideoTestGate()
        let joined = VideoTestSignal()
        let secondDone = VideoTestFlag()
        let log = VideoTestLog()
        session.screenStartJoinObserver = { Task { await joined.signal() } }
        let start = Self.screenStart(session, gate: gate, log: log, name: "capture")
        let first = Task { @MainActor in try await session.runScreenStart(start) }
        await gate.waitUntilStarted()

        let second = Task { @MainActor in
            try await session.runScreenStart(start)
            await secondDone.set()
        }
        await joined.wait()
        let finishedEarly = await secondDone.value
        XCTAssertFalse(finishedEarly, "A joined request must wait for the pending start")
        await gate.release()

        try await first.value
        try await second.value
        XCTAssertTrue(session.isCapturingScreen)
        let entries = await log.entries
        XCTAssertEqual(entries, ["start capture"])
    }

    @MainActor
    func testScreenStartAfterStopVideoReplacesTheStalePendingStart() async throws {
        let session = Self.secretSession()
        let firstGate = VideoTestGate()
        let secondGate = VideoTestGate()
        let log = VideoTestLog()
        session.screenStopOverride = {}
        await secondGate.release()
        let first = Task { @MainActor in
            try await session.runScreenStart(
                Self.screenStart(session, gate: firstGate, log: log, name: "first")
            )
        }
        await firstGate.waitUntilStarted()

        await session.stopVideo()
        let second = Task { @MainActor in
            try await session.runScreenStart(
                Self.screenStart(session, gate: secondGate, log: log, name: "second")
            )
        }
        await Task.yield()
        await firstGate.release()

        do {
            try await first.value
            XCTFail("The stopped start must not succeed")
        } catch is CancellationError {
        }
        try await second.value
        XCTAssertTrue(session.isCapturingScreen)
        let entries = await log.entries
        XCTAssertEqual(entries, ["start first", "stop first", "start second"])
    }

    @MainActor
    func testStopVideoCancelsAScreenStartWaitingForStaleCleanup() async {
        let session = Self.secretSession()
        let firstGate = VideoTestGate()
        let secondGate = VideoTestGate()
        let log = VideoTestLog()
        session.screenStopOverride = {}
        await secondGate.release()
        let first = Task { @MainActor in
            try await session.runScreenStart(
                Self.screenStart(session, gate: firstGate, log: log, name: "first")
            )
        }
        await firstGate.waitUntilStarted()
        await session.stopVideo()

        let second = Task { @MainActor in
            try await session.runScreenStart(
                Self.screenStart(session, gate: secondGate, log: log, name: "second")
            )
        }
        await Task.yield()
        // The second start is waiting for the first one's cleanup.
        await session.stopVideo()
        await firstGate.release()

        _ = try? await first.value
        do {
            try await second.value
            XCTFail("A start waiting for cleanup must be cancelled by stopVideo()")
        } catch is CancellationError {
        } catch {
            XCTFail("Unexpected error: \(error)")
        }
        XCTAssertFalse(session.isCapturingScreen)
        let entries = await log.entries
        XCTAssertEqual(entries, ["start first", "stop first"])
    }

    @MainActor
    func testStopVideoCancelsAScreenStartThatHasNotRunYet() async {
        let session = Self.secretSession()
        let log = VideoTestLog()
        // stopVideo() invalidates the operation synchronously before it
        // suspends; this runs it in the window before the scheduled start.
        session.screenStartScheduledObserver = { _ = session.beginVideoOperation() }

        do {
            try await session.runScreenStart { operation in
                try session.validateVideoOperation(operation)
                await log.append("start capture")
            }
            XCTFail("A start scheduled before stopVideo() must be cancelled")
        } catch is CancellationError {
        } catch {
            XCTFail("Unexpected error: \(error)")
        }
        let entries = await log.entries
        XCTAssertEqual(entries, [])
    }

    @MainActor
    private static func screenStart(
        _ session: IXRealtimeWebRTCSession,
        gate: VideoTestGate,
        log: VideoTestLog,
        name: String
    ) -> @MainActor (IXRealtimeVideoOperation) async throws -> Void {
        { operation in
            try session.validateVideoOperation(operation)
            session.isCapturingScreen = true
            do {
                try await session.completeVideoStart(operation) {
                    await log.append("start \(name)")
                    await gate.wait()
                } cancel: {
                    await log.append("stop \(name)")
                }
            } catch {
                if session.currentVideoOperation == operation {
                    session.isCapturingScreen = false
                }
                throw error
            }
        }
    }

    @MainActor
    func testLiveSessionIsNotReadyBeforeSessionStarted() throws {
        let live = IXRealtimeWebRTCSession(
            liveClient: Self.liveClient(recorder: LiveOfferRecorder()),
            options: .init(instructions: "Hi."),
            onEvent: { _ in }
        )
        XCTAssertFalse(live.hasStartedLiveSession)

        live.observeLiveEvent(try IXRealtimeEvent(
            data: Data(#"{"type":"session.updated"}"#.utf8)
        ))
        XCTAssertFalse(live.hasStartedLiveSession)
        live.observeLiveEvent(try IXRealtimeEvent(
            data: Data(#"{"type":"session.started","session":{"id":"live_1"}}"#.utf8)
        ))
        XCTAssertTrue(live.hasStartedLiveSession)

        XCTAssertTrue(Self.secretSession().hasStartedLiveSession)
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

private actor VideoTestLog {
    private(set) var entries: [String] = []

    func append(_ entry: String) {
        entries.append(entry)
    }
}

private actor VideoTestSignal {
    private var signaled = false
    private var waiters: [CheckedContinuation<Void, Never>] = []

    func signal() {
        signaled = true
        waiters.forEach { $0.resume() }
        waiters.removeAll()
    }

    func wait() async {
        guard !signaled else { return }
        await withCheckedContinuation { waiters.append($0) }
    }
}
