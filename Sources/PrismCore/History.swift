import Foundation

typealias HistoryObject = [String: Any]

public struct HistoryExport: Sendable {
    public let chats: Int
    public let projects: Int
    public let empty: Int
}

public enum HistoryScope: Sendable {
    case all
    case current
    case selected(Set<String>)
}

public struct HistoryChoice: Identifiable, Sendable {
    public let id: String
    public let title: String
    public let project: String?
    public let archived: Bool
    public let updated: Date
    fileprivate let record: HistoryThread
}

fileprivate struct HistoryThread: Sendable {
    let cwd: String
    let projectID: String
    let legacy: Bool
}

private struct HistoryProject {
    let id: String
    let name: String
    let roots: [String]
    var payload: HistoryObject { ["id": id, "name": name, "roots": roots] }
}

private struct HistoryCatalog {
    var projects: [HistoryProject] = []
    var choices: [HistoryChoice] = []

    static func load(_ session: Session, scope: HistoryScope) async throws -> Self {
        var result = Self()
        var scoped = false
        var selected: Set<String>?
        switch scope {
        case .all: break
        case .current: scoped = true
        case .selected(let ids):
            guard !ids.isEmpty else { throw PrismError.historySelection }
            selected = ids
        }
        try await session.pages("project/list", ["limit": 50]) { row in
            guard let id = row["id"] as? String, let name = row["name"] as? String else { throw PrismError.historyRead }
            let roots = (row["roots"] as? [HistoryObject] ?? []).compactMap { $0["path"] as? String }
            result.projects.append(HistoryProject(id: id, name: name, roots: roots))
        }
        let roots = result.projects.flatMap { project in project.roots.map { ($0, project) } }
            .sorted { $0.0.count > $1.0.count }
        var seen = Set<String>(), related = Set<String>()
        for archived in [false, true] {
            try await session.pages("thread/list", ["limit": 40, "modelProviders": [String](),
                                                     "archived": archived, "currentAccountOnly": scoped]) { row in
                guard let id = row["id"] as? String else { throw PrismError.historyRead }
                guard selected?.contains(id) != false, seen.insert(id).inserted else { return }
                let cwd = row["cwd"] as? String ?? ""
                let projectID = row["projectId"] as? String ?? ""
                let project = projectID.isEmpty
                    ? roots.first { !$0.0.isEmpty && (cwd == $0.0 || cwd.hasPrefix($0.0 + "/")) }?.1
                    : result.projects.first { $0.id == projectID }
                if let project = project { related.insert(project.id) }
                let title = row["name"] as? String ?? String((row["preview"] as? String ?? "").prefix(100))
                let updated = row["updatedAt"] as? Int ?? 0
                let record = HistoryThread(cwd: cwd, projectID: projectID, legacy: row["historyMode"] as? String != "paginated")
                result.choices.append(HistoryChoice(id: id, title: title.isEmpty ? "Без названия" : title,
                    project: project?.name, archived: archived, updated: Date(timeIntervalSince1970: Double(updated)), record: record))
            }
        }
        if let selected = selected, selected != seen { throw PrismError.historySelection }
        if scoped || selected != nil { result.projects.removeAll { !related.contains($0.id) } }
        return result
    }
}

extension CodexRuntime {
    public func historyChoices(home: URL) async throws -> [HistoryChoice] {
        try await connected(home: home, mode: .history) { session in
            try await HistoryCatalog.load(session, scope: .all).choices
        }
    }

    public func exportHistory(home: URL, to url: URL, password: String, scope: HistoryScope = .all,
                              progress: @Sendable (Int, Int) async -> Void) async throws -> HistoryExport {
        guard url.pathExtension.lowercased() == "prismhistory" else { throw PrismError.unsafeFile }
        let previous = try PrivateFile.read(url, limit: 65 * 1024 * 1024)
        return try await connected(home: home, mode: .history) { session in
            let catalog = try await HistoryCatalog.load(session, scope: scope)
            let projects = catalog.projects.map(\.payload)
            guard !catalog.choices.isEmpty || !projects.isEmpty else { throw PrismError.historyEmpty }
            var threads: [HistoryObject] = []
            var empty = 0, bytes = 0
            for (index, chat) in catalog.choices.enumerated() {
                try Task.checkCancellation()
                await progress(index + 1, catalog.choices.count)
                let id = chat.id, legacy = chat.record.legacy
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
                threads.append(["id": id, "title": chat.title, "updated": Int(chat.updated.timeIntervalSince1970),
                                "cwd": chat.record.cwd, "project": chat.record.projectID,
                                "archived": chat.archived, "messages": messages])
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
