import Foundation

struct IXCodexSSEParser {
    struct Result {
        var text = ""
        var completedResponse: IXJSONValue?
        var streamedItems: [IXJSONValue] = []
        var errorMessage: String?
        var eventTypes: [String] = []
        var eventKeys: [String: [String]] = [:]
    }

    /// Recovery only. A transport may stop mid-scalar in the last event.
    /// Never feed a repaired response back into tool dispatch.
    func interruptedDraft(_ data: Data) -> String {
        let source: String
        if let valid = String(data: data, encoding: .utf8) {
            source = valid
        } else {
            let boundaries = ["\n\n", "\n\r\n"].compactMap {
                data.range(of: Data($0.utf8), options: .backwards)?.upperBound
            }
            guard let end = boundaries.max(),
                  let prefix = String(data: data[..<end], encoding: .utf8) else { return "" }
            source = prefix
        }
        var draft = ""
        _ = try? parseEvents(source) { draft += $0 }
        return draft
    }

    func parse(_ data: Data) throws -> Result {
        guard let source = String(data: data, encoding: .utf8) else {
            throw IXCodexError.invalidResponse("SSE stream is not UTF-8")
        }
        return try parseEvents(source)
    }

    static func decodeEvent(_ block: String) -> [String: IXJSONValue]? {
        let payload = block.split(separator: "\n")
            .compactMap { line -> String? in
                guard line.hasPrefix("data:") else { return nil }
                return String(line.dropFirst(5)).trimmingCharacters(in: .whitespaces)
            }
            .joined(separator: "\n")
        guard !payload.isEmpty, payload != "[DONE]",
              let eventData = payload.data(using: .utf8),
              let event = try? IXJSONValue.decode(eventData) else { return nil }
        return event.objectValue
    }

    private func parseEvents(_ source: String, onDelta: ((String) -> Void)? = nil) throws -> Result {
        var result = Result()
        var pendingItems: [String: [String: IXJSONValue]] = [:]
        var argumentBuffers: [String: String] = [:]
        let normalized = source.replacingOccurrences(of: "\r\n", with: "\n")
        for block in normalized.components(separatedBy: "\n\n") {
            guard let object = Self.decodeEvent(block),
                  let type = object["type"]?.stringValue else {
                continue
            }
            guard result.completedResponse == nil else {
                throw IXCodexError.invalidResponse("ChatGPT sent events after completion.")
            }
            result.eventTypes.append(type)
            result.eventKeys[type] = Array(
                Set(result.eventKeys[type, default: []]).union(object.keys)
            ).sorted()
            switch type {
            case "response.output_text.delta", "response.refusal.delta":
                if let delta = object["delta"]?.stringValue {
                    result.text += delta
                    onDelta?(delta)
                }
            case "response.output_item.added":
                if let itemID = object["item"]?["id"]?.stringValue
                    ?? object["item_id"]?.stringValue
                    ?? object["item"]?["call_id"]?.stringValue
                    ?? object["item"]?["tool_call_id"]?.stringValue {
                    var item = object["item"]?.objectValue ?? [:]
                    item["id"] = item["id"] ?? .string(itemID)
                    if let callID = object["call_id"] { item["call_id"] = callID }
                    if let name = object["name"] { item["name"] = name }
                    pendingItems[itemID] = item
                }
            case "response.function_call_arguments.delta", "response.custom_tool_call_input.delta":
                if let itemID = object["item_id"]?.stringValue ?? object["call_id"]?.stringValue,
                   let delta = object["delta"]?.stringValue {
                    argumentBuffers[itemID, default: ""] += delta
                }
            case "response.function_call_arguments.done", "response.custom_tool_call_input.done":
                if let itemID = object["item_id"]?.stringValue ?? object["call_id"]?.stringValue {
                    var item = pendingItems[itemID] ?? [:]
                    item["id"] = item["id"] ?? .string(itemID)
                    item["type"] = item["type"] ?? .string(
                        type.hasPrefix("response.custom_")
                            ? "custom_tool_call"
                            : "function_call"
                    )
                    if let arguments = object["arguments"]?.stringValue ?? object["input"]?.stringValue {
                        item[type.hasPrefix("response.custom_") ? "input" : "arguments"] = .string(arguments)
                    } else if let arguments = argumentBuffers[itemID] {
                        item[type.hasPrefix("response.custom_") ? "input" : "arguments"] = .string(arguments)
                    }
                    if let name = object["name"]?.stringValue { item["name"] = .string(name) }
                    item["call_id"] = item["call_id"] ?? object["call_id"] ?? .string(itemID)
                    pendingItems[itemID] = item
                }
            case "response.output_item.done":
                if var item = object["item"]?.objectValue {
                    let itemID = item["id"]?.stringValue
                        ?? object["item_id"]?.stringValue
                        ?? item["call_id"]?.stringValue
                    if let itemID, let arguments = argumentBuffers[itemID], item["arguments"] == nil {
                        item["arguments"] = .string(arguments)
                    }
                    result.streamedItems.append(.object(item))
                } else if let itemID = object["item_id"]?.stringValue ?? object["call_id"]?.stringValue,
                          var item = pendingItems[itemID] {
                    if let arguments = argumentBuffers[itemID], item["arguments"] == nil {
                        item["arguments"] = .string(arguments)
                    }
                    if item["status"]?.stringValue == "in_progress" { item["status"] = .string("completed") }
                    result.streamedItems.append(.object(item))
                }
            case "response.completed", "response.done":
                guard let response = object["response"], response.objectValue != nil,
                      response["status"] == nil && type == "response.completed" ||
                        response["status"]?.stringValue == "completed" else {
                    throw IXCodexError.invalidResponse("ChatGPT did not complete its response.")
                }
                result.completedResponse = response
            case "response.incomplete", "response.cancelled", "response.canceled":
                throw IXCodexError.invalidResponse("ChatGPT interrupted its response.")
            case "response.failed":
                result.errorMessage = object["response"]?["error"]?["message"]?.stringValue
                    ?? "ChatGPT response failed."
            case "error":
                result.errorMessage = object["message"]?.stringValue
                    ?? object["error"]?["message"]?.stringValue
                    ?? "ChatGPT response failed."
            default:
                break
            }
        }
        if let errorMessage = result.errorMessage {
            throw IXCodexError.invalidResponse(errorMessage)
        }
        // An empty terminal output may rely on streamed items. Every observed
        // tool must be represented in the batch we are about to expose.
        if let terminal = result.completedResponse {
            let output = terminal["output"]?.arrayValue ?? []
            let finalItems = output.isEmpty ? result.streamedItems : output
            let toolTypes: Set<String> = ["function_call", "custom_tool_call", "tool_call"]
            var finalIDs = Set<String>()
            for item in finalItems where toolTypes.contains(item["type"]?.stringValue ?? "") {
                for key in ["id", "call_id", "tool_call_id"] {
                    if let id = item[key]?.stringValue { finalIDs.insert(id) }
                }
            }
            func finished(_ id: String) -> Bool {
                finalIDs.contains(id) || ["id", "call_id", "tool_call_id"].contains { key in
                    pendingItems[id]?[key]?.stringValue.map(finalIDs.contains) == true
                }
            }
            for (id, item) in pendingItems where toolTypes.contains(item["type"]?.stringValue ?? "") ||
                item["call_id"] != nil || item["tool_call_id"] != nil || item["name"] != nil {
                guard finished(id) else {
                    throw IXCodexError.malformedToolCall("ChatGPT did not finish every tool call.")
                }
            }
            for id in argumentBuffers.keys {
                guard finished(id) else {
                    throw IXCodexError.malformedToolCall("ChatGPT did not finish streaming tool arguments.")
                }
            }
        }
        return result
    }
}
