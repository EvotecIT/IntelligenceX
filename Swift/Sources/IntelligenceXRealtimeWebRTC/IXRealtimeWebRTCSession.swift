import Foundation
import IntelligenceXCodex
import IntelligenceXRealtime
@preconcurrency import LiveKitWebRTC
#if os(iOS)
import AVFAudio
#endif

public enum IXRealtimeConnectionState: Sendable, Equatable {
    case idle
    case connecting
    case connected
    case disconnected
    case failed(String)
}

/// Selects the platform audio-session policy for a Realtime conversation.
///
/// Products must opt in to the CarPlay policy because AVAudioSession cannot
/// reliably infer whether a shared Realtime client is currently presented on
/// the phone, Watch, or vehicle display.
public enum IXRealtimeAudioSessionProfile: Sendable, Equatable {
    /// Voice processing and speaker routing suitable for a handheld device.
    case voiceConversation

    /// Apple's voice-based CarPlay conversation policy: `.playAndRecord`, the
    /// default mode, and no mixing or forced speaker-route options.
    case carPlayConversation
}

/// Coalesces the several delegate and audio-lifecycle callbacks that can all
/// describe the same transport state. Realtime clients configure a session
/// when it first becomes connected, so forwarding duplicate `.connected`
/// callbacks can create a session-update feedback loop.
struct IXRealtimeConnectionStateGate {
    private(set) var state: IXRealtimeConnectionState = .idle

    mutating func accepts(_ next: IXRealtimeConnectionState) -> Bool {
        guard next != state else { return false }
        state = next
        return true
    }
}

@MainActor
public final class IXRealtimeWebRTCSession: NSObject {
    public typealias EventHandler = @MainActor @Sendable (IXRealtimeEvent) async -> Void
    public typealias StateHandler = @MainActor @Sendable (IXRealtimeConnectionState) -> Void

    private let credentialExpiresAt: Date?
    private let negotiate: @Sendable (String) async throws -> IXLiveSessionAnswer
    /// Whether the offer carries a send-only video section for GPT-Live.
    public let sendsVideo: Bool
    /// GPT-Live expects the offer after ICE gathering has finished.
    private let waitsForICEGathering: Bool
    private let audioSessionProfile: IXRealtimeAudioSessionProfile
    private let onEvent: EventHandler
    private let onState: StateHandler
    private nonisolated let delegateEventBridge = IXRealtimeDelegateEventBridge()
    private var peerConnection: LKRTCPeerConnection?
    private var dataChannel: LKRTCDataChannel?
    private var localAudioTrack: LKRTCAudioTrack?
    private var remoteAudioTracks: [String: LKRTCAudioTrack] = [:]
    private var outputPlaybackEnabled = true
    private var ownsAudioSession = false
    private var audioSessionOwnerID: UUID?
    private(set) var lifecycleGeneration: UInt64 = 0
    private var pendingEventData: [(generation: UInt64, data: Data)] = []
    private var isDeliveringEvents = false
    private var audioSessionObserverTokens: [NSObjectProtocol] = []
    private var microphoneWasEnabledBeforeInterruption = false
    private var isRecoveringAudioSession = false
    private var connectionStateGate = IXRealtimeConnectionStateGate()
    var videoSender: LKRTCRtpSender?
    var videoSource: LKRTCVideoSource?
    var videoTrack: LKRTCVideoTrack?
    var videoFrameCapturer: LKRTCVideoCapturer?
#if os(iOS) || os(macOS)
    var cameraCapturer: LKRTCCameraVideoCapturer?
    var isCapturingScreen = false
    /// Test seams for capture shutdown; nil uses the camera and ReplayKit.
    var cameraStopOverride: (@MainActor () async -> Void)?
    var screenStopOverride: (@MainActor () async -> Void)?
#endif
    var videoOperationGeneration: UInt64 = 0
    var videoStartsInFlight = 0
    var videoStartWaiters: [CheckedContinuation<Void, Never>] = []
    /// Stops a detached session's ReplayKit capture. A new screen start waits
    /// for it so the old stop cannot end the new capture.
    var screenTeardownTask: Task<Void, Never>?
    /// A screen start still waiting for ReplayKit; repeated requests join it.
    var pendingScreenStart: IXRealtimePendingScreenStart?
    /// Test seams: called when a request joins a pending screen start, and
    /// right after a new screen start is scheduled.
    var screenStartJoinObserver: (@MainActor () -> Void)?
    var screenStartScheduledObserver: (@MainActor () -> Void)?
    private var liveSessionStarted = false

    /// The opaque GPT-Live session ID returned by `/v1/live/sessions`, or nil
    /// for a Realtime session.
    public private(set) var liveSessionID: String?

    /// Indicates whether the Realtime event channel can currently accept
    /// session updates, tool outputs, and response requests.
    public var isReady: Bool {
        peerConnection?.connectionState == .connected &&
            dataChannel?.readyState == .open &&
            hasStartedLiveSession
    }

    /// GPT-Live accepts commands only after `session.started`; Realtime
    /// sessions are ready as soon as the transport is.
    var hasStartedLiveSession: Bool {
        !waitsForICEGathering || liveSessionStarted
    }

    /// Controls whether the local microphone track is sent to Realtime without
    /// disconnecting the peer or disturbing output playback.
    public var isMicrophoneEnabled: Bool {
        localAudioTrack?.isEnabled == true
    }

    /// Indicates whether received Realtime audio is allowed to render locally.
    public var isOutputPlaybackEnabled: Bool {
        outputPlaybackEnabled
    }

    public init(
        secret: IXRealtimeClientSecret,
        exchange: any IXRealtimeSDPExchanging = IXOpenAIRealtimeSDPExchange(),
        audioSessionProfile: IXRealtimeAudioSessionProfile = .voiceConversation,
        onEvent: @escaping EventHandler,
        onState: @escaping StateHandler = { _ in }
    ) {
        self.credentialExpiresAt = secret.expiresAt
        self.negotiate = { offer in
            IXLiveSessionAnswer(
                sessionID: nil,
                sdp: try await exchange.exchange(offer: offer, secret: secret)
            )
        }
        self.sendsVideo = false
        self.waitsForICEGathering = false
        self.audioSessionProfile = audioSessionProfile
        self.onEvent = onEvent
        self.onState = onState
        super.init()
    }

    /// Creates a GPT-Live session. The SDP offer is sent with the session
    /// settings to `/v1/live/sessions`; when `options.sendsVideo` is set the
    /// offer includes a send-only video section, and `startCameraVideo` or
    /// `sendVideoFrame` can then share video without renegotiating. Decode
    /// received events with `IXLiveEvent(_:)`.
    public init(
        liveClient: IXLiveClient,
        options: IXLiveSessionOptions,
        tools: [IXCodexToolDefinition] = [],
        audioSessionProfile: IXRealtimeAudioSessionProfile = .voiceConversation,
        onEvent: @escaping EventHandler,
        onState: @escaping StateHandler = { _ in }
    ) {
        self.credentialExpiresAt = nil
        self.negotiate = { offer in
            try await liveClient.createSession(
                options: options,
                tools: tools,
                offer: offer
            )
        }
        self.sendsVideo = options.sendsVideo
        self.waitsForICEGathering = true
        self.audioSessionProfile = audioSessionProfile
        self.onEvent = onEvent
        self.onState = onState
        super.init()
    }

    isolated deinit {
        releaseResources(reportIdle: false)
    }

    public func connect() async throws {
        if let credentialExpiresAt, credentialExpiresAt <= Date() {
            throw IXCodexError.authenticationRequired
        }
        disconnect()
        let expectedGeneration = lifecycleGeneration
        let audioSessionOwnerID = UUID()
        var activatedAudioSession = false
        outputPlaybackEnabled = true
        try await withTaskCancellationHandler {
            do {
                try await IXRealtimeAppleAudioSession.shared.activate(
                    ownerID: audioSessionOwnerID,
                    profile: audioSessionProfile
                )
                activatedAudioSession = true
                try validateConnection(generation: expectedGeneration)
                ownsAudioSession = true
                self.audioSessionOwnerID = audioSessionOwnerID
                installAudioSessionObservers(generation: expectedGeneration)
                try await connectPeer(generation: expectedGeneration)
                try validateConnection(generation: expectedGeneration)
            } catch {
                let wasInvalidated = Task.isCancelled ||
                    lifecycleGeneration != expectedGeneration
                let ownershipWasAttached = ownsAudioSession &&
                    self.audioSessionOwnerID == audioSessionOwnerID
                if lifecycleGeneration == expectedGeneration {
                    disconnect()
                }
                if activatedAudioSession && !ownershipWasAttached {
                    await IXRealtimeAppleAudioSession.shared.deactivate(
                        ownerID: audioSessionOwnerID
                    )
                }
                if wasInvalidated {
                    throw CancellationError()
                }
                throw error
            }
        } onCancel: {
            Task { @MainActor [weak self] in
                guard let self,
                      self.lifecycleGeneration == expectedGeneration else {
                    return
                }
                self.disconnect()
            }
        }
    }

    private func validateConnection(generation: UInt64) throws {
        try Task.checkCancellation()
        guard lifecycleGeneration == generation else {
            throw CancellationError()
        }
    }

    private func connectPeer(generation: UInt64) async throws {
        try validateConnection(generation: generation)
        reportState(.connecting)
        let peerFactory = await IXRealtimeWebRTCPeerFactoryProvider.shared
            .factory()
            .value
        try validateConnection(generation: generation)
        let configuration = LKRTCConfiguration()
        configuration.sdpSemantics = .unifiedPlan
        let constraints = LKRTCMediaConstraints(mandatoryConstraints: nil, optionalConstraints: nil)
        guard let peer = peerFactory.peerConnection(
            with: configuration,
            constraints: constraints,
            delegate: self
        ) else {
            throw IXCodexError.invalidResponse("WebRTC peer connection could not be created")
        }
        peerConnection = peer

        let audioSource = peerFactory.audioSource(with: constraints)
        let track = peerFactory.audioTrack(with: audioSource, trackId: "ix-microphone")
        let processingResult = track.setAudioProcessingOptions(
            .communication()
        )
        guard processingResult.isSuccess else {
            throw IXCodexError.invalidResponse(
                "WebRTC communication audio processing could not be enabled: " +
                    processingResult.message
            )
        }
        localAudioTrack = track
        guard peer.add(track, streamIds: ["ix-realtime"]) != nil else {
            throw IXCodexError.invalidResponse("WebRTC microphone track could not be added")
        }

        if sendsVideo {
            try addVideoTransceiver(peer: peer, factory: peerFactory)
        }

        let channel = peer.dataChannel(forLabel: "oai-events", configuration: LKRTCDataChannelConfiguration())
        channel?.delegate = self
        dataChannel = channel

        let offerConstraints = LKRTCMediaConstraints(
            mandatoryConstraints: [
                "OfferToReceiveAudio": "true",
                "OfferToReceiveVideo": "false",
            ],
            optionalConstraints: nil
        )
        let offer = try await createOffer(peer: peer, constraints: offerConstraints)
        try validateConnection(generation: generation)
        try await setLocalDescription(offer, peer: peer)
        try validateConnection(generation: generation)
        var offerSDP = offer.sdp
        if waitsForICEGathering {
            offerSDP = try await gatheredOfferSDP(peer: peer, generation: generation)
                ?? offer.sdp
        }
        let negotiated = try await negotiate(offerSDP)
        try validateConnection(generation: generation)
        liveSessionID = negotiated.sessionID
        let answer = LKRTCSessionDescription(type: .answer, sdp: negotiated.sdp)
        try await setRemoteDescription(answer, peer: peer)
        try validateConnection(generation: generation)
    }

    @discardableResult
    public func send(_ event: IXJSONValue) throws -> Bool {
        guard let dataChannel, isReady else {
            let channelState = dataChannel.map {
                String(describing: $0.readyState)
            } ?? "missing"
            let peerState = peerConnection.map {
                String(describing: $0.connectionState)
            } ?? "missing"
            throw IXCodexError.invalidResponse(
                "Realtime data channel is not open (channel: \(channelState), peer: \(peerState))"
            )
        }
        let data = try event.encodedData()
        return dataChannel.sendData(LKRTCDataBuffer(data: data, isBinary: false))
    }

    public func disconnect() {
        releaseResources(reportIdle: true)
    }

    private func releaseResources(reportIdle: Bool) {
        lifecycleGeneration &+= 1
        removeAudioSessionObservers()
        pendingEventData.removeAll(keepingCapacity: true)
        let detachedDataChannel = dataChannel
        detachedDataChannel?.delegate = nil
        dataChannel = nil
        let detachedLocalAudioTrack = localAudioTrack
        localAudioTrack = nil
        let detachedVideo = detachVideo()
        liveSessionID = nil
        liveSessionStarted = false
        let detachedRemoteAudioTracks = Array(remoteAudioTracks.values)
        remoteAudioTracks.removeAll()
        let detachedPeerConnection = peerConnection
        detachedPeerConnection?.delegate = nil
        peerConnection = nil
        let shouldDeactivateAudioSession = ownsAudioSession
        let detachedAudioSessionOwnerID = audioSessionOwnerID
        ownsAudioSession = false
        audioSessionOwnerID = nil
        if reportIdle {
            reportState(.idle)
        }

        let teardown = IXRealtimeWebRTCTeardown(
            dataChannel: detachedDataChannel,
            localAudioTrack: detachedLocalAudioTrack,
            remoteAudioTracks: detachedRemoteAudioTracks,
            peerConnection: detachedPeerConnection
        )
        Task.detached(priority: .utility) {
            detachedVideo.perform()
            teardown.perform()
            if shouldDeactivateAudioSession,
               let detachedAudioSessionOwnerID {
                await IXRealtimeAppleAudioSession.shared.deactivate(
                    ownerID: detachedAudioSessionOwnerID
                )
            }
        }
    }

    private func enqueueEventData(_ data: Data) {
        pendingEventData.append((lifecycleGeneration, data))
        guard !isDeliveringEvents else { return }
        isDeliveringEvents = true
        Task { @MainActor [weak self] in
            await self?.drainEventData()
        }
    }

    private func drainEventData() async {
        defer { isDeliveringEvents = false }
        while !pendingEventData.isEmpty {
            let pending = pendingEventData.removeFirst()
            guard pending.generation == lifecycleGeneration else { continue }
            guard let event = try? IXRealtimeEvent(data: pending.data) else {
                continue
            }
            observeLiveEvent(event)
            await onEvent(event)
            guard pending.generation == lifecycleGeneration else { return }
        }
    }

    /// Marks a GPT-Live session ready once `session.started` arrives, and
    /// reports `.connected` then if the transport is already open.
    func observeLiveEvent(_ event: IXRealtimeEvent) {
        guard waitsForICEGathering, event.type == "session.started" else { return }
        liveSessionStarted = true
        if isReady {
            reportState(.connected)
        }
    }

    public func setMicrophoneEnabled(_ isEnabled: Bool) {
        localAudioTrack?.isEnabled = isEnabled
    }

    /// Immediately mutes or restores received Realtime audio without waiting
    /// for a server-side output-buffer acknowledgement.
    public func setOutputPlaybackEnabled(_ isEnabled: Bool) {
        outputPlaybackEnabled = isEnabled
        for track in remoteAudioTracks.values {
            track.isEnabled = isEnabled
        }
    }

    private func installAudioSessionObservers(generation: UInt64) {
#if os(iOS)
        removeAudioSessionObservers()
        let center = NotificationCenter.default
        audioSessionObserverTokens = [
            center.addObserver(
                forName: AVAudioSession.interruptionNotification,
                object: AVAudioSession.sharedInstance(),
                queue: .main
            ) { [weak self] notification in
                let rawType = notification.userInfo?[
                    AVAudioSessionInterruptionTypeKey
                ] as? UInt
                let rawOptions = notification.userInfo?[
                    AVAudioSessionInterruptionOptionKey
                ] as? UInt
                Task { @MainActor [weak self] in
                    await self?.handleAudioInterruption(
                        rawType: rawType,
                        rawOptions: rawOptions,
                        generation: generation
                    )
                }
            },
            center.addObserver(
                forName: AVAudioSession.routeChangeNotification,
                object: AVAudioSession.sharedInstance(),
                queue: .main
            ) { [weak self] notification in
                let rawReason = notification.userInfo?[
                    AVAudioSessionRouteChangeReasonKey
                ] as? UInt
                Task { @MainActor [weak self] in
                    await self?.handleAudioRouteChange(
                        rawReason: rawReason,
                        generation: generation
                    )
                }
            },
            center.addObserver(
                forName: AVAudioSession.mediaServicesWereResetNotification,
                object: AVAudioSession.sharedInstance(),
                queue: .main
            ) { [weak self] _ in
                Task { @MainActor [weak self] in
                    await self?.recoverAudioSession(generation: generation)
                }
            },
        ]
#endif
    }

    private func removeAudioSessionObservers() {
        let center = NotificationCenter.default
        for token in audioSessionObserverTokens {
            center.removeObserver(token)
        }
        audioSessionObserverTokens = []
        microphoneWasEnabledBeforeInterruption = false
        isRecoveringAudioSession = false
    }

#if os(iOS)
    private func handleAudioInterruption(
        rawType: UInt?,
        rawOptions: UInt?,
        generation: UInt64
    ) async {
        guard generation == lifecycleGeneration,
              let rawType,
              let type = AVAudioSession.InterruptionType(rawValue: rawType) else { return }
        switch type {
        case .began:
            microphoneWasEnabledBeforeInterruption = isMicrophoneEnabled
            setMicrophoneEnabled(false)
            reportState(.disconnected)
        case .ended:
            let options = AVAudioSession.InterruptionOptions(
                rawValue: rawOptions ?? 0
            )
            guard options.contains(.shouldResume) else {
                reportState(.failed("Audio interruption did not allow the voice session to resume"))
                return
            }
            await recoverAudioSession(generation: generation)
            if generation == lifecycleGeneration, microphoneWasEnabledBeforeInterruption {
                setMicrophoneEnabled(true)
            }
        @unknown default:
            reportState(.failed("Unknown audio interruption state"))
        }
    }

    private func handleAudioRouteChange(
        rawReason: UInt?,
        generation: UInt64
    ) async {
        guard generation == lifecycleGeneration,
              let rawReason,
              let reason = AVAudioSession.RouteChangeReason(
                rawValue: rawReason
              ) else { return }

        switch reason {
        case .newDeviceAvailable,
             .oldDeviceUnavailable,
             .noSuitableRouteForCategory,
             .wakeFromSleep:
            await recoverAudioSession(generation: generation)
        case .unknown,
             .categoryChange,
             .override,
             .routeConfigurationChange:
            // Reapplying `.playAndRecord` produces a category-change
            // notification itself. Recovering from that notification creates
            // an unbounded AVAudioSession loop and blocks the UI thread.
            break
        @unknown default:
            break
        }
    }
#endif

    private func recoverAudioSession(generation: UInt64) async {
        guard generation == lifecycleGeneration,
              let audioSessionOwnerID,
              ownsAudioSession,
              !isRecoveringAudioSession else { return }
        isRecoveringAudioSession = true
        defer { isRecoveringAudioSession = false }
        do {
            try await IXRealtimeAppleAudioSession.shared.recover(ownerID: audioSessionOwnerID)
            guard generation == lifecycleGeneration else { return }
            if isReady {
                reportState(.connected)
            }
        } catch {
            guard generation == lifecycleGeneration else { return }
            reportState(.failed(error.localizedDescription))
        }
    }

    private func reportState(_ state: IXRealtimeConnectionState) {
        guard connectionStateGate.accepts(state) else { return }
        onState(state)
    }

    /// Waits for ICE gathering to finish so the offer carries its candidates,
    /// as OpenAI's GPT-Live WebRTC guide does before posting the offer.
    private func gatheredOfferSDP(
        peer: LKRTCPeerConnection,
        generation: UInt64,
        timeout: Duration = .seconds(10)
    ) async throws -> String? {
        let deadline = ContinuousClock.now.advanced(by: timeout)
        while peer.iceGatheringState != .complete {
            guard ContinuousClock.now < deadline else {
                throw IXCodexError.invalidResponse("Timed out while gathering ICE candidates")
            }
            try await Task.sleep(for: .milliseconds(20))
            try validateConnection(generation: generation)
        }
        return peer.localDescription?.sdp
    }

    private func createOffer(
        peer: LKRTCPeerConnection,
        constraints: LKRTCMediaConstraints
    ) async throws -> LKRTCSessionDescription {
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<LKRTCSessionDescription, Error>) in
            peer.offer(for: constraints) { description, error in
                if let error {
                    continuation.resume(throwing: error)
                } else if let description {
                    continuation.resume(returning: description)
                } else {
                    continuation.resume(throwing: IXCodexError.invalidResponse("WebRTC offer is missing"))
                }
            }
        }
    }

    private func setLocalDescription(
        _ description: LKRTCSessionDescription,
        peer: LKRTCPeerConnection
    ) async throws {
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            peer.setLocalDescription(description) { error in
                if let error { continuation.resume(throwing: error) }
                else { continuation.resume() }
            }
        }
    }

    private func setRemoteDescription(
        _ description: LKRTCSessionDescription,
        peer: LKRTCPeerConnection
    ) async throws {
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            peer.setRemoteDescription(description) { error in
                if let error { continuation.resume(throwing: error) }
                else { continuation.resume() }
            }
        }
    }
}

/// LiveKit/WebRTC close and AVAudioSession deactivation can synchronously wait
/// on media and XPC queues. Detaching the already-disowned objects keeps those
/// waits off the UI actor while retaining them until teardown is complete.
private final class IXRealtimeWebRTCTeardown: @unchecked Sendable {
    private let dataChannel: LKRTCDataChannel?
    private let localAudioTrack: LKRTCAudioTrack?
    private let remoteAudioTracks: [LKRTCAudioTrack]
    private let peerConnection: LKRTCPeerConnection?

    init(
        dataChannel: LKRTCDataChannel?,
        localAudioTrack: LKRTCAudioTrack?,
        remoteAudioTracks: [LKRTCAudioTrack],
        peerConnection: LKRTCPeerConnection?
    ) {
        self.dataChannel = dataChannel
        self.localAudioTrack = localAudioTrack
        self.remoteAudioTracks = remoteAudioTracks
        self.peerConnection = peerConnection
    }

    func perform() {
        dataChannel?.close()
        localAudioTrack?.isEnabled = false
        for track in remoteAudioTracks {
            track.isEnabled = false
        }
        peerConnection?.close()
    }
}

extension IXRealtimeWebRTCSession: LKRTCDataChannelDelegate {
    nonisolated public func dataChannelDidChangeState(_ dataChannel: LKRTCDataChannel) {
        Task { @MainActor [weak self] in
            guard let self, dataChannel === self.dataChannel else { return }
            if dataChannel.readyState == .open, self.hasStartedLiveSession {
                self.reportState(.connected)
            }
            if dataChannel.readyState == .closed { self.reportState(.disconnected) }
        }
    }

    nonisolated public func dataChannel(
        _ dataChannel: LKRTCDataChannel,
        didReceiveMessageWith buffer: LKRTCDataBuffer
    ) {
        let data = buffer.data
        delegateEventBridge.enqueue { @MainActor [weak self] in
            guard let self, dataChannel === self.dataChannel else { return }
            self.enqueueEventData(data)
        }
    }
}

/// Preserves callback order while crossing from WebRTC's delegate queue to
/// the main actor. Creating one unstructured task per callback can reorder two
/// adjacent Realtime events under load, which is especially harmful for tool
/// arguments and response-completion events.
private final class IXRealtimeDelegateEventBridge: @unchecked Sendable {
    typealias Delivery = @MainActor @Sendable () async -> Void

    private let lock = NSLock()
    private var deliveries: [Delivery] = []
    private var isDraining = false

    func enqueue(_ delivery: @escaping Delivery) {
        lock.lock()
        deliveries.append(delivery)
        let shouldStart = !isDraining
        if shouldStart {
            isDraining = true
        }
        lock.unlock()

        guard shouldStart else { return }
        Task { @MainActor [self] in
            await drain()
        }
    }

    @MainActor
    private func drain() async {
        while let delivery = next() {
            await delivery()
        }
    }

    private func next() -> Delivery? {
        lock.lock()
        defer { lock.unlock() }
        guard !deliveries.isEmpty else {
            isDraining = false
            return nil
        }
        return deliveries.removeFirst()
    }
}

extension IXRealtimeWebRTCSession: LKRTCPeerConnectionDelegate {
    nonisolated public func peerConnection(_ peerConnection: LKRTCPeerConnection, didChange stateChanged: LKRTCSignalingState) {}
    nonisolated public func peerConnection(_ peerConnection: LKRTCPeerConnection, didAdd stream: LKRTCMediaStream) {}
    nonisolated public func peerConnection(_ peerConnection: LKRTCPeerConnection, didRemove stream: LKRTCMediaStream) {}
    nonisolated public func peerConnectionShouldNegotiate(_ peerConnection: LKRTCPeerConnection) {}
    nonisolated public func peerConnection(_ peerConnection: LKRTCPeerConnection, didChange newState: LKRTCIceConnectionState) {}
    nonisolated public func peerConnection(_ peerConnection: LKRTCPeerConnection, didChange newState: LKRTCIceGatheringState) {}
    nonisolated public func peerConnection(_ peerConnection: LKRTCPeerConnection, didGenerate candidate: LKRTCIceCandidate) {}
    nonisolated public func peerConnection(_ peerConnection: LKRTCPeerConnection, didRemove candidates: [LKRTCIceCandidate]) {}
    nonisolated public func peerConnection(_ peerConnection: LKRTCPeerConnection, didOpen dataChannel: LKRTCDataChannel) {}

    nonisolated public func peerConnection(
        _ peerConnection: LKRTCPeerConnection,
        didAdd receiver: LKRTCRtpReceiver,
        streams: [LKRTCMediaStream]
    ) {
        Task { @MainActor [weak self] in
            guard let self,
                  peerConnection === self.peerConnection,
                  let track = receiver.track as? LKRTCAudioTrack else {
                return
            }
            self.remoteAudioTracks[receiver.receiverId] = track
            track.isEnabled = self.outputPlaybackEnabled
        }
    }

    nonisolated public func peerConnection(
        _ peerConnection: LKRTCPeerConnection,
        didRemove receiver: LKRTCRtpReceiver
    ) {
        Task { @MainActor [weak self] in
            guard let self,
                  peerConnection === self.peerConnection else {
                return
            }
            self.remoteAudioTracks.removeValue(forKey: receiver.receiverId)
        }
    }

    nonisolated public func peerConnection(
        _ peerConnection: LKRTCPeerConnection,
        didChange newState: LKRTCPeerConnectionState
    ) {
        Task { @MainActor [weak self] in
            guard let self, peerConnection === self.peerConnection else { return }
            switch newState {
            // A connected peer does not guarantee that the event data channel is
            // open yet. `dataChannelDidChangeState` is the readiness signal used
            // before callers send session configuration or tool events.
            case .connected:
                if self.dataChannel?.readyState == .open, self.hasStartedLiveSession {
                    self.reportState(.connected)
                }
            // Report transport loss even when ICE may recover later. Clients
            // need this signal to stop sending events and begin their own
            // bounded recovery policy.
            case .disconnected: self.reportState(.disconnected)
            case .closed: self.reportState(.disconnected)
            case .failed: self.reportState(.failed("WebRTC connection failed"))
            default: break
            }
        }
    }
}
