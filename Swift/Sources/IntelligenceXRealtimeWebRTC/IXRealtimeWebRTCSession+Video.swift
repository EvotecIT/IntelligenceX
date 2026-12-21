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
        let generation = lifecycleGeneration
        await stopScreenCapture()
        try validateVideoGeneration(generation)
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
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            capturer.startCapture(with: device, format: format, fps: rate) { error in
                if let error {
                    continuation.resume(throwing: error)
                } else {
                    continuation.resume()
                }
            }
        }
        // `disconnect()` during start-up stops the capturer before it starts,
        // so a capture that finishes afterwards must be stopped here.
        if lifecycleGeneration != generation {
            await capturer.stopCapture()
            throw CancellationError()
        }
    }

    /// Shares this app's screen with GPT-Live using ReplayKit in-app capture.
    /// The system asks the user for permission the first time. Only the app's
    /// own windows are captured; sharing the whole device needs a broadcast
    /// upload extension that passes frames to `sendVideoFrame`.
    public func startScreenVideo(maximumDimension: Int32 = 1280) async throws {
        try attachVideoTrack()
        guard let videoSource, let videoFrameCapturer else { return }
        let generation = lifecycleGeneration
        await cameraCapturer?.stopCapture()
        try validateVideoGeneration(generation)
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
        } catch {
            if lifecycleGeneration == generation {
                isCapturingScreen = false
            }
            throw error
        }
        // Teardown during start-up saw no running capture, so stop it here.
        if lifecycleGeneration != generation {
            try? await recorder.stopCapture()
            throw CancellationError()
        }
    }

    private func validateVideoGeneration(_ generation: UInt64) throws {
        guard lifecycleGeneration == generation else {
            throw CancellationError()
        }
    }

    func stopScreenCapture() async {
        guard isCapturingScreen else { return }
        isCapturingScreen = false
        try? await RPScreenRecorder.shared().stopCapture()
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

    /// Stops sharing video. The call keeps running and video can be started
    /// again without renegotiation.
    public func stopVideo() async {
        let generation = lifecycleGeneration
#if os(iOS) || os(macOS)
        await cameraCapturer?.stopCapture()
        await stopScreenCapture()
#endif
        // A reconnect while capture was stopping owns a new sender.
        guard lifecycleGeneration == generation else { return }
        videoSender?.track = nil
    }

    func detachVideo() -> IXRealtimeWebRTCVideoTeardown {
#if os(iOS) || os(macOS)
        let camera = cameraCapturer
        cameraCapturer = nil
        let screen = isCapturingScreen
        isCapturingScreen = false
#endif
        videoSender?.track = nil
        let teardown = IXRealtimeWebRTCVideoTeardown(track: videoTrack)
#if os(iOS) || os(macOS)
        teardown.camera = camera
        teardown.stopsScreenCapture = screen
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
    var stopsScreenCapture = false
#endif

    init(track: LKRTCVideoTrack?) {
        self.track = track
    }

    func perform() {
#if os(iOS) || os(macOS)
        camera?.stopCapture()
        if stopsScreenCapture {
            RPScreenRecorder.shared().stopCapture(handler: nil)
        }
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
