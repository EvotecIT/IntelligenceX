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
