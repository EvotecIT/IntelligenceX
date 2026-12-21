import Foundation
import IntelligenceXCodex
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// Starts GPT-Live WebRTC sessions with `POST /v1/live/sessions`.
///
/// Live has no ephemeral client secret: the SDP offer and session settings are
/// sent together with the caller's own credential, and the response carries the
/// SDP answer. The client sends the bearer token from `authSession`, so the
/// token never leaves the device that holds it.
public actor IXLiveClient {
    private let endpoint: URL
    private let authSession: IXCodexAuthSession
    private let httpClient: any IXHTTPClient
    private let userAgent: String
    private let requestTimeoutInterval: TimeInterval

    public init(
        authSession: IXCodexAuthSession,
        endpoint: URL = URL(string: "https://api.openai.com/v1/live/sessions")!,
        httpClient: any IXHTTPClient = IXURLSessionHTTPClient(),
        userAgent: String = "intelligencex-swift/0.1",
        requestTimeoutInterval: TimeInterval = 12
    ) {
        self.authSession = authSession
        self.endpoint = endpoint
        self.httpClient = httpClient
        self.userAgent = userAgent
        self.requestTimeoutInterval = requestTimeoutInterval
    }

    public func createSession(
        options: IXLiveSessionOptions,
        tools: [IXCodexToolDefinition] = [],
        offer: String,
        retryUnauthorized: Bool = true
    ) async throws -> IXLiveSessionAnswer {
        guard endpoint.scheme?.lowercased() == "https" else {
            throw IXCodexError.invalidResponse("The Live sessions endpoint must use HTTPS")
        }
        try IXCodexToolSchemaValidator.validate(tools)
        try IXLiveSessionRequest.validate(offer: offer, options: options)
        let body = try IXLiveSessionRequest.body(
            options: options,
            tools: tools,
            offer: offer
        ).encodedData()
        let timeout = requestTimeoutInterval
        return try await IXElapsedDeadline.run(timeoutInterval: timeout) {
            try await self.createSessionWithinDeadline(
                body: body,
                retryUnauthorized: retryUnauthorized
            )
        }
    }

    private func createSessionWithinDeadline(
        body: Data,
        retryUnauthorized: Bool
    ) async throws -> IXLiveSessionAnswer {
        let authorization = try await authSession.requestAuthorization()
        var response = try await send(body: body, bundle: authorization.bundle)
        if response.statusCode == 401 && retryUnauthorized {
            // Recovery stays bound to the account and sign-in generation that
            // made the request, so a sign-in change cannot replay this offer
            // and its settings under another account.
            let recovered = try await authSession.recoverRejectedBundle(authorization)
            let current = try await authSession.validateRecoveredAuthorization(recovered)
            guard current.bundle.accountID == authorization.bundle.accountID else {
                throw CancellationError()
            }
            response = try await send(body: body, bundle: current.bundle)
        }
        guard (200..<300).contains(response.statusCode) else {
            let value = try? IXJSONValue.decode(response.body)
            let message = value?["error"]?["message"]?.stringValue
                ?? value?["message"]?.stringValue
                ?? String(data: response.body, encoding: .utf8)
                ?? "Unknown error"
            throw IXCodexError.requestFailed(status: response.statusCode, message: message)
        }
        return try IXLiveSessionAnswer(data: response.body)
    }

    private func send(body: Data, bundle: IXCodexAuthBundle) async throws -> IXHTTPResponse {
        var request = URLRequest(url: endpoint)
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.setValue("Bearer \(bundle.accessToken)", forHTTPHeaderField: "Authorization")
        if let accountID = bundle.accountID {
            request.setValue(accountID, forHTTPHeaderField: "ChatGPT-Account-ID")
        }
        request.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        request.httpBody = body
        return try await httpClient.send(request, timeoutInterval: requestTimeoutInterval)
    }
}
