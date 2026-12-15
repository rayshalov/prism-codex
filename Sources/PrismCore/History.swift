import Foundation

typealias HistoryObject = [String: Any]

public struct HistoryExport: Sendable {
    public let chats: Int
    public let projects: Int
    public let empty: Int
}

extension CodexRuntime {
    // All reads are scoped to the local app-server. No plans, tool calls, instructions,
    // command output, images, credentials or repository contents go into the archive.
    public func exportHistory(home: URL, to url: URL, password: String,
                              progress: @Sendable (Int, Int) async -> Void) async throws -> HistoryExport {
        guard url.pathExtension.lowercased() == "prismhistory" else { throw PrismError.unsafeFile }
        let previous = try PrivateFile.read(url, limit: 65 * 1024 * 1024)
        return try await connected(home: home, mode: .history) { session in
            var projects: [HistoryObject] = []
            try await session.pages("project/list", ["limit": 50]) { row in
                guard let id = row["id"] as? String, let name = row["name"] as? String else { throw PrismError.historyRead }
                let roots = (row["roots"] as? [HistoryObject] ?? []).compactMap { $0["path"] as? String }
                projects.append(["id": id, "name": name, "roots": roots])
            }
            var threads: [HistoryObject] = []
            var seen = Set<String>()
            for archived in [false, true] {
                try await session.pages("thread/list", ["limit": 40, "modelProviders": [String](),
                                                         "archived": archived, "currentAccountOnly": true]) { row in
                    guard let id = row["id"] as? String else { throw PrismError.historyRead }
                    guard seen.insert(id).inserted else { return }
                    let preview = (row["preview"] as? String ?? "").prefix(100)
                    let title = row["name"] as? String ?? String(preview)
                    threads.append(["id": id, "title": title.isEmpty ? "Без названия" : title,
                                    "updated": row["updatedAt"] as? Int ?? 0, "cwd": row["cwd"] as? String ?? "",
                                    "project": row["projectId"] as? String ?? "", "archived": archived,
                                    "legacy": row["historyMode"] as? String != "paginated"])
                }
            }
            guard !threads.isEmpty || !projects.isEmpty else { throw PrismError.historyEmpty }
            var empty = 0, bytes = 0
            for index in threads.indices {
                try Task.checkCancellation()
                await progress(index + 1, threads.count)
                guard let id = threads[index]["id"] as? String else { throw PrismError.historyRead }
                let legacy = threads[index].removeValue(forKey: "legacy") as? Bool == true
                var messages: [HistoryObject] = []
                func append(_ item: HistoryObject) throws {
                    guard let message = Self.message(item) else { return }
                    bytes += message.text.utf8.count
                    guard bytes <= 64 * 1024 * 1024 else { throw PrismError.historySize }
                    messages.append(["role": message.role, "text": message.text])
                }
                if !legacy {
                    try await session.pages("thread/items/list", [
                        "threadId": id, "sortDirection": "asc", "limit": 48, "deferImages": true,
                        "deferOutput": ["commandExecution": true, "mcpToolCall": true]
                    ]) { entry in
                        guard let item = entry["item"] as? HistoryObject else { throw PrismError.historyRead }
                        try append(item)
                    }
                }
                if legacy || messages.isEmpty {
                    try await session.pages("thread/turns/list", [
                        "threadId": id, "sortDirection": "asc", "limit": 2, "itemsView": "full", "deferImages": true
                    ]) { turn in
                        guard let items = turn["items"] as? [HistoryObject] else { throw PrismError.historyRead }
                        for item in items { try append(item) }
                    }
                }
                if messages.isEmpty { empty += 1 }
                threads[index]["messages"] = messages
            }
            try Task.checkCancellation()
            let data = try Self.historyFile(["version": 1, "projects": projects, "chats": threads], password: password)
            try Task.checkCancellation()
            try PrivateFile.write(data, to: url, replacing: previous, limit: 65 * 1024 * 1024)
            return HistoryExport(chats: threads.count, projects: projects.count, empty: empty)
        }
    }

    private static func message(_ item: HistoryObject) -> (role: String, text: String)? {
        switch item["type"] as? String {
        case "userMessage":
            let parts = (item["content"] as? [HistoryObject] ?? []).compactMap { part -> String? in
                switch part["type"] as? String {
                case "text": return part["text"] as? String
                case "image", "localImage", "imageRef": return "[Изображение]"
                default: return nil
                }
            }
            let text = parts.joined(separator: "\n")
            return text.isEmpty ? nil : ("user", text)
        case "agentMessage":
            guard let text = item["text"] as? String, !text.isEmpty else { return nil }
            return ("assistant", text)
        default: return nil
        }
    }

    private static func historyFile(_ archive: HistoryObject, password: String) throws -> Data {
        var body = try JSONSerialization.data(withJSONObject: archive, options: [.withoutEscapingSlashes])
        defer { body.resetBytes(in: 0..<body.count) }
        guard body.count <= 64 * 1024 * 1024 else { throw PrismError.historySize }
        return try Transfer.encrypt(body, password: password, magic: Data("PRHST\u{1}".utf8))
    }
}

extension Session {
    func pages(_ method: String, _ params: HistoryObject, receive: (HistoryObject) throws -> Void) async throws {
        var requestParams = params
        var cursors = Set<String>()
        while true {
            try Task.checkCancellation()
            let page: HistoryObject
            do { page = try await request(method, requestParams) }
            catch is CancellationError { throw CancellationError() }
            catch { throw PrismError.historyRead }
            guard let rows = page["data"] as? [HistoryObject] else { throw PrismError.historyRead }
            for row in rows { try receive(row) }
            guard let cursor = page["nextCursor"] as? String, !cursor.isEmpty else { return }
            guard cursors.insert(cursor).inserted else { throw PrismError.historyRead }
            requestParams["cursor"] = cursor
        }
    }
}
