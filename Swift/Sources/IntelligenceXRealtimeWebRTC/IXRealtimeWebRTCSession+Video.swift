import CoreVideo
import Foundation
import IntelligenceXCodex
import IntelligenceXRealtime
@preconcurrency import LiveKitWebRTC
#if os(iOS) || os(macOS)
import AVFoundation
import ReplayKit
#endif

/// Camera selection for live video sent to GPT-Live.
public enum IXRealtimeCameraPosition: Sendable, Equatable {
    case front
    case back
}

/// Frame orientation for pixel buffers passed to `sendVideoFrame`.
public enum IXRealtimeVideoRotation: Sendable, Equatable {
    case none
    case clockwise90
    case clockwise180
    case clockwise270
}

extension IXRealtimeWebRTCSession {
    /// Indicates whether a video track is currently attached to the
    /// send-only video sender.
    public var isVideoEnabled: Bool {
        videoSender?.track != nil
    }

    func addVideoTransceiver(
        peer: LKRTCPeerConnection,
        factory: LKRTCPeerConnectionFactory
    ) throws {
        let transceiverInit = LKRTCRtpTransceiverInit()
        transceiverInit.direction = .sendOnly
        transceiverInit.streamIds = ["ix-realtime"]
        guard let transceiver = peer.addTransceiver(
            of: .video,
            init: transceiverInit
        ) else {
            throw IXCodexError.invalidResponse("WebRTC video transceiver could not be added")
        }
        let source = factory.videoSource()
        videoSender = transceiver.sender
        videoSource = source
        videoTrack = factory.videoTrack(with: source, trackId: "ix-camera")
        videoFrameCapturer = LKRTCVideoCapturer(delegate: source)
    }

    /// Attaches the video track so frames reach GPT-Live. The model only sees
    /// video while the track is attached.
    private func attachVideoTrack() throws {
        guard sendsVideo, let videoSender, let videoTrack else {
            throw IXCodexError.invalidResponse(
                "Video input needs a GPT-Live session created with sendsVideo"
            )
        }
        if videoSender.track == nil {
            videoSender.track = videoTrack
        }
    }

    /// Sends one frame from any source (screen capture, AR, a custom camera
    /// pipeline). GPT-Live samples and resizes incoming frames, so callers do
    /// not need to send every captured frame.
    public func sendVideoFrame(
        _ pixelBuffer: CVPixelBuffer,
        timestampNanoseconds: Int64,
        rotation: IXRealtimeVideoRotation = .none
    ) throws {
        try attachVideoTrack()
        videoFrameSink()?.send(
            pixelBuffer,
            timestampNanoseconds: timestampNanoseconds,
            rotation: rotation
        )
    }

    func videoFrameSink() -> IXRealtimeVideoFrameSink? {
        guard let videoSource, let videoFrameCapturer else { return nil }
        return IXRealtimeVideoFrameSink(source: videoSource, capturer: videoFrameCapturer)
    }

}

/// Identifies one video start or stop. A later start, `stopVideo()` or
/// `disconnect()` makes earlier operations stale.
struct IXRealtimeVideoOperation: Equatable {
    let lifecycle: UInt64
    let video: UInt64
}

/// A screen start still waiting for ReplayKit, with the operation it owns.
struct IXRealtimePendingScreenStart {
    let task: Task<Void, Error>
    let operation: IXRealtimeVideoOperation
}

extension IXRealtimeWebRTCSession {
    /// Starts a video operation and makes any pending one stale.
    func beginVideoOperation() -> IXRealtimeVideoOperation {
        videoOperationGeneration &+= 1
        return currentVideoOperation
    }

    var currentVideoOperation: IXRealtimeVideoOperation {
        IXRealtimeVideoOperation(
            lifecycle: lifecycleGeneration,
            video: videoOperationGeneration
        )
    }

    func validateVideoOperation(_ operation: IXRealtimeVideoOperation) throws {
        guard currentVideoOperation == operation else {
            throw CancellationError()
        }
    }

    /// Runs the final, suspending step of a capture start. A start that
    /// finishes after `stopVideo()`, a newer start or `disconnect()` already
    /// ran is stopped again, because those saw no running capture to stop.
    func completeVideoStart(
        _ operation: IXRealtimeVideoOperation,
        start: () async throws -> Void,
        cancel: () async -> Void
    ) async throws {
        try validateVideoOperation(operation)
        videoStartsInFlight += 1
        defer { finishVideoStart() }
        try await start()
        guard currentVideoOperation == operation else {
            await cancel()
            throw CancellationError()
        }
    }

    /// Waits until earlier capture starts have finished, including stopping
    /// a superseded one, so a newer start never shares a capturer that an
    /// older start is about to stop.
    func waitForPendingVideoStarts() async {
        while videoStartsInFlight > 0 {
            await withCheckedContinuation { videoStartWaiters.append($0) }
        }
    }

    private func finishVideoStart() {
        videoStartsInFlight -= 1
        guard videoStartsInFlight == 0 else { return }
        let waiters = videoStartWaiters
        videoStartWaiters.removeAll()
        waiters.forEach { $0.resume() }
    }

    /// Waits for a previous session's ReplayKit stop before a new screen
    /// capture starts on the shared recorder.
    func waitForScreenTeardown() async {
        await screenTeardownTask?.value
    }

    /// Stops sharing video. The call keeps running and video can be started
    /// again without renegotiation. Pending camera or screen starts are
    /// cancelled.
    public func stopVideo() async {
        let operation = beginVideoOperation()
#if os(iOS) || os(macOS)
        await stopCameraCapture()
        // A reconnect or a newer video operation owns the capture from here.
        guard currentVideoOperation == operation else { return }
        await stopScreenCapture()
#endif
        guard currentVideoOperation == operation else { return }
        videoSender?.track = nil
    }

#if os(iOS) || os(macOS)
    /// Starts the device camera and shares it with GPT-Live. The app must
    /// already hold camera permission. Frames are scaled down to fit
    /// `maximumDimension` before encoding.
    public func startCameraVideo(
        position: IXRealtimeCameraPosition = .back,
        maximumDimension: Int32 = 1280,
        framesPerSecond: Int = 15
    ) async throws {
        try attachVideoTrack()
        guard let videoSource else { return }
        let operation = beginVideoOperation()
        await waitForPendingVideoStarts()
        try validateVideoOperation(operation)
        await stopScreenCapture()
        try validateVideoOperation(operation)
        let devices = LKRTCCameraVideoCapturer.captureDevices()
        let wanted: AVCaptureDevice.Position = position == .front ? .front : .back
        guard let device = devices.first(where: { $0.position == wanted }) ?? devices.first else {
            throw IXCodexError.invalidResponse("No camera is available for video input")
        }
        let formats = LKRTCCameraVideoCapturer.supportedFormats(for: device)
        guard let format = Self.cameraFormat(
            formats,
            maximumDimension: maximumDimension
        ) else {
            throw IXCodexError.invalidResponse("The camera has no usable video format")
        }
        let maximumRate = format.videoSupportedFrameRateRanges
            .map(\.maxFrameRate)
            .max() ?? Double(framesPerSecond)
        let rate = max(1, min(framesPerSecond, Int(maximumRate)))
        let dimensions = CMVideoFormatDescriptionGetDimensions(format.formatDescription)
        let scale = min(
            1,
            Double(maximumDimension) / Double(max(dimensions.width, dimensions.height))
        )
        videoSource.adaptOutputFormat(
            toWidth: Int32(Double(dimensions.width) * scale),
            height: Int32(Double(dimensions.height) * scale),
            fps: Int32(rate)
        )
        let capturer = cameraCapturer ?? LKRTCCameraVideoCapturer(delegate: videoSource)
        cameraCapturer = capturer
        try await completeVideoStart(operation) {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
                capturer.startCapture(with: device, format: format, fps: rate) { error in
                    if let error {
                        continuation.resume(throwing: error)
                    } else {
                        continuation.resume()
                    }
                }
            }
        } cancel: {
            await capturer.stopCapture()
        }
    }

    /// Shares this app's screen with GPT-Live using ReplayKit in-app capture.
    /// The system asks the user for permission the first time. Only the app's
    /// own windows are captured; sharing the whole device needs a broadcast
    /// upload extension that passes frames to `sendVideoFrame`.
    public func startScreenVideo(maximumDimension: Int32 = 1280) async throws {
        try await runScreenStart { operation in
            try await self.beginScreenCapture(
                operation,
                maximumDimension: maximumDimension
            )
        }
    }

    /// Runs one screen start at a time. Like every video start and stop, a
    /// request takes its video operation synchronously when it is made,
    /// before any suspension, so any later start, `stopVideo()` or
    /// `disconnect()` cancels it.
    ///
    /// A repeated request while ReplayKit is still starting joins that start
    /// if it still owns the current operation. A start made stale by
    /// `stopVideo()` or a camera start is awaited for its cleanup by the new
    /// start, which then checks its own operation again. Once the capture is
    /// running, a repeated request keeps it. A cancelled caller gets
    /// `CancellationError` but does not stop a capture other callers may
    /// share; `stopVideo()` stops it.
    func runScreenStart(
        _ start: @escaping @MainActor (IXRealtimeVideoOperation) async throws -> Void
    ) async throws {
        if let pending = pendingScreenStart,
           pending.operation == currentVideoOperation {
            screenStartJoinObserver?()
            try await pending.task.value
            try Task.checkCancellation()
            return
        }
        let stale = pendingScreenStart?.task
        // Cancels any older camera or screen start.
        let operation = beginVideoOperation()
        if stale == nil, isCapturingScreen {
            return
        }
        let task = Task { @MainActor in
            if let stale {
                _ = try? await stale.value
                try self.validateVideoOperation(operation)
                if self.isCapturingScreen {
                    return
                }
            }
            try await start(operation)
        }
        pendingScreenStart = IXRealtimePendingScreenStart(task: task, operation: operation)
        screenStartScheduledObserver?()
        defer {
            if pendingScreenStart?.task == task {
                pendingScreenStart = nil
            }
        }
        try await task.value
        try Task.checkCancellation()
    }

    private func beginScreenCapture(
        _ operation: IXRealtimeVideoOperation,
        maximumDimension: Int32
    ) async throws {
        try validateVideoOperation(operation)
        try attachVideoTrack()
        guard let videoSource, let videoFrameCapturer else { return }
        await waitForPendingVideoStarts()
        try validateVideoOperation(operation)
        await stopCameraCapture()
        try validateVideoOperation(operation)
        await waitForScreenTeardown()
        try validateVideoOperation(operation)
        let recorder = RPScreenRecorder.shared()
        guard recorder.isAvailable else {
            throw IXCodexError.invalidResponse("Screen capture is not available")
        }
        // The output size follows the first frame, so the screen keeps its
        // aspect ratio instead of being cropped to a square.
        let sink = IXRealtimeVideoFrameSink(
            source: videoSource,
            capturer: videoFrameCapturer,
            maximumDimension: maximumDimension,
            framesPerSecond: 10
        )
        isCapturingScreen = true
        do {
            try await completeVideoStart(operation) {
                try await recorder.startCapture { sampleBuffer, bufferType, error in
                    guard error == nil,
                          bufferType == .video,
                          let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else {
                        return
                    }
                    let time = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
                    sink.send(
                        pixelBuffer,
                        timestampNanoseconds: Int64(CMTimeGetSeconds(time) * 1_000_000_000),
                        rotation: .none
                    )
                }
            } cancel: {
                try? await recorder.stopCapture()
            }
        } catch {
            if currentVideoOperation == operation {
                isCapturingScreen = false
            }
            throw error
        }
    }

    func stopCameraCapture() async {
        if let cameraStopOverride {
            await cameraStopOverride()
        } else {
            await cameraCapturer?.stopCapture()
        }
    }

    func stopScreenCapture() async {
        guard isCapturingScreen else { return }
        isCapturingScreen = false
        if let screenStopOverride {
            await screenStopOverride()
        } else {
            try? await RPScreenRecorder.shared().stopCapture()
        }
    }

    /// Picks the smallest camera format that still covers the requested size,
    /// falling back to the largest available.
    static func cameraFormat(
        _ formats: [AVCaptureDevice.Format],
        maximumDimension: Int32
    ) -> AVCaptureDevice.Format? {
        let sized = formats.map { format -> (AVCaptureDevice.Format, Int32) in
            let dimensions = CMVideoFormatDescriptionGetDimensions(format.formatDescription)
            return (format, max(dimensions.width, dimensions.height))
        }
        return sized
            .filter { $0.1 >= maximumDimension }
            .min { $0.1 < $1.1 }?.0
            ?? sized.max { $0.1 < $1.1 }?.0
    }
#endif

    func detachVideo() -> IXRealtimeWebRTCVideoTeardown {
        // A start from this session must not be joined by the next one.
        pendingScreenStart = nil
#if os(iOS) || os(macOS)
        let camera = cameraCapturer
        cameraCapturer = nil
        if isCapturingScreen {
            isCapturingScreen = false
            // ReplayKit's recorder is shared, so this stop is kept and awaited
            // by the next screen start instead of running unordered.
            let previous = screenTeardownTask
            let stopOverride = screenStopOverride
            screenTeardownTask = Task { @MainActor in
                await previous?.value
                if let stopOverride {
                    await stopOverride()
                } else {
                    try? await RPScreenRecorder.shared().stopCapture()
                }
            }
        }
#endif
        videoSender?.track = nil
        let teardown = IXRealtimeWebRTCVideoTeardown(track: videoTrack)
#if os(iOS) || os(macOS)
        teardown.camera = camera
#endif
        videoSender = nil
        videoSource = nil
        videoTrack = nil
        videoFrameCapturer = nil
        return teardown
    }
}

/// Stops camera capture away from the main actor during session teardown.
final class IXRealtimeWebRTCVideoTeardown: @unchecked Sendable {
    private let track: LKRTCVideoTrack?
#if os(iOS) || os(macOS)
    var camera: LKRTCCameraVideoCapturer?
#endif

    init(track: LKRTCVideoTrack?) {
        self.track = track
    }

    func perform() {
#if os(iOS) || os(macOS)
        camera?.stopCapture()
#endif
        track?.isEnabled = false
    }
}

/// Delivers frames into the WebRTC video source. LiveKit's video source is
/// thread-safe, so capture callbacks can send frames from their own queues.
final class IXRealtimeVideoFrameSink: @unchecked Sendable {
    private let source: LKRTCVideoSource
    private let capturer: LKRTCVideoCapturer
    private let maximumDimension: Int32?
    private let framesPerSecond: Int32
    private let lock = NSLock()
    private var adaptedSize: (width: Int, height: Int)?

    /// With `maximumDimension`, the output format is set from the first frame
    /// and again whenever the frame size changes, scaled to keep its aspect ratio.
    init(
        source: LKRTCVideoSource,
        capturer: LKRTCVideoCapturer,
        maximumDimension: Int32? = nil,
        framesPerSecond: Int32 = 15
    ) {
        self.source = source
        self.capturer = capturer
        self.maximumDimension = maximumDimension
        self.framesPerSecond = framesPerSecond
    }

    static func scaledSize(
        width: Int,
        height: Int,
        maximumDimension: Int32
    ) -> (width: Int32, height: Int32) {
        let scale = min(1, Double(maximumDimension) / Double(max(width, height, 1)))
        return (Int32(Double(width) * scale), Int32(Double(height) * scale))
    }

    func send(
        _ pixelBuffer: CVPixelBuffer,
        timestampNanoseconds: Int64,
        rotation: IXRealtimeVideoRotation
    ) {
        if let maximumDimension {
            let width = CVPixelBufferGetWidth(pixelBuffer)
            let height = CVPixelBufferGetHeight(pixelBuffer)
            lock.lock()
            let changed = adaptedSize.map { $0.width != width || $0.height != height } ?? true
            if changed {
                adaptedSize = (width, height)
            }
            lock.unlock()
            if changed {
                let size = Self.scaledSize(
                    width: width,
                    height: height,
                    maximumDimension: maximumDimension
                )
                source.adaptOutputFormat(
                    toWidth: size.width,
                    height: size.height,
                    fps: framesPerSecond
                )
            }
        }
        let frame = LKRTCVideoFrame(
            buffer: LKRTCCVPixelBuffer(pixelBuffer: pixelBuffer),
            rotation: rotation.webRTCRotation,
            timeStampNs: timestampNanoseconds
        )
        source.capturer(capturer, didCapture: frame)
    }
}

extension IXRealtimeVideoRotation {
    var webRTCRotation: LKRTCVideoRotation {
        switch self {
        case .none: ._0
        case .clockwise90: ._90
        case .clockwise180: ._180
        case .clockwise270: ._270
        }
    }
}
