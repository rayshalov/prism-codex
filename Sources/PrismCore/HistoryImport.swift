import Foundation
import Darwin

struct Archive: Codable, Sendable {
    struct Project: Codable, Sendable { let id: String; let name: String; let roots: [String] }
    struct Message: Codable, Sendable, Equatable { let role: String; let text: String }
    struct Chat: Codable, Sendable {
        let id, title, cwd, project: String
        let updated: Int
        let archived: Bool
        let messages: [Message]
        var root: String? = nil
    }
    let version: Int
    let projects: [Project]
    let chats: [Chat]
    var device: String? = nil
    var platform: String? = nil

    static func read(_ url: URL, password: String) throws -> Self {
        let limit = 65 * 1024 * 1024
        guard let data = try PrivateFile.read(url, limit: limit) else { throw PrismError.fileIO }
        var plain = try Transfer.decrypt(data, password: password, magic: Data("PRHST\u{1}".utf8), limit: limit)
        defer { plain.resetBytes(in: 0..<plain.count) }
        return try decode(plain)
    }

    static func decode(_ plain: Data) throws -> Self {
        guard let value = try? JSONDecoder().decode(Self.self, from: plain), value.version == 1,
              Set(value.projects.map(\.id)).count == value.projects.count,
              Set(value.chats.map { $0.id.lowercased() }).count == value.chats.count,
              value.projects.allSatisfy({ !$0.id.isEmpty && !$0.name.isEmpty && $0.roots.allSatisfy { !$0.isEmpty } }),
              value.chats.allSatisfy({ chat in
                  UUID(uuidString: chat.id)?.uuidString.lowercased() == chat.id.lowercased() &&
                  (0...253402300799).contains(chat.updated) &&
                  chat.messages.allSatisfy { $0.role == "user" || $0.role == "assistant" }
              }) else { throw PrismError.invalidArchive }
        return value
    }
}

public struct HistoryImport: Sendable {
    public let added, skipped, projects: Int
}

extension CodexRuntime {
    public func importHistory(home: URL, from url: URL, password: String,
                              choose: @Sendable (String, String) async -> URL?,
                              progress: @Sendable (Int, Int) async -> Void) async throws -> HistoryImport {
        let archive = try Archive.read(url, password: password)
        return try await connected(home: home, mode: .history) { session in
            var existing = Set<String>()
            for archived in [false, true] {
                try await session.pages("thread/list", ["limit": 50, "modelProviders": [String](), "archived": archived, "currentAccountOnly": false]) {
                    if let id = $0["id"] as? String { existing.insert(id.lowercased()) }
                }
            }
            var projectIDs: [String: String] = [:]
            var folders: [String: URL] = [:]
            var localProjects: [String: [String]] = [:]
            try await session.pages("project/list", ["limit": 50]) { p in
                guard let id = p["id"] as? String else { throw PrismError.historyRead }
                projectIDs[id] = id
                let roots = (p["roots"] as? [HistoryObject] ?? []).compactMap { $0["path"] as? String }
                localProjects[id] = roots
                if let original = (p["metadata"] as? [String: String])?["prismSource"] { projectIDs[original] = id }
            }
            // All folder decisions precede any writes. A foreign path is a display hint only.
            for project in archive.projects {
                for (i, root) in project.roots.enumerated() where folders[root] == nil {
                    if let local = projectIDs[project.id], let roots = localProjects[local], i < roots.count,
                       FileManager.default.fileExists(atPath: roots[i]) {
                        folders[root] = URL(fileURLWithPath: roots[i], isDirectory: true)
                    } else {
                        guard let dir = await choose(project.name, root) else { throw CancellationError() }
                        folders[root] = dir.resolvingSymlinksInPath()
                    }
                }
            }
            let fresh = archive.chats.filter { !existing.contains($0.id.lowercased()) &&
                $0.messages.contains(where: { $0.role == "user" && !$0.text.isEmpty }) }
            var cwd: [String: URL] = [:]
            var fallback: URL?
            var assignments: [String: String] = [:]
            for chat in fresh {
                let match = archive.projects.first { $0.id == chat.project }
                let roots = (match?.roots ?? Array(folders.keys)).sorted { $0.count > $1.count }
                let original = roots.first { Self.contains($0, chat.cwd) }
                if let source = original ?? match?.roots.first, let local = folders[source] {
                    cwd[chat.id] = Self.localFolder(source, local, chat.cwd)
                } else {
                    if fallback == nil { fallback = await choose("Чаты без рабочей папки", "") }
                    guard let folder = fallback else { throw CancellationError() }
                    cwd[chat.id] = folder.resolvingSymlinksInPath()
                }
                assignments[chat.id] = match?.id ?? archive.projects.first { $0.roots.contains(original ?? "") }?.id
            }
            var created = 0
            do {
                for project in archive.projects where projectIDs[project.id] == nil {
                    let roots = project.roots.compactMap { folders[$0].map { ["path": $0.path] } }
                    let result = try await session.request("project/create", [
                        "idempotencyKey": "prism-" + project.id, "name": project.name, "roots": roots,
                        "metadata": ["prismSource": project.id]
                    ])
                    guard let id = (result["project"] as? HistoryObject)?["id"] as? String else { throw PrismError.historyImport }
                    projectIDs[project.id] = id
                    created += 1
                }
                for (index, chat) in fresh.enumerated() {
                    await progress(index + 1, fresh.count)
                    guard let directory = cwd[chat.id] else { throw PrismError.historyImport }
                    let id = chat.id.lowercased()
                    try Self.install(chat, home: home, cwd: directory)
                    let read = try await session.request("thread/read", ["threadId": id])
                    guard let record = read["thread"] as? HistoryObject, record["id"] as? String == id else {
                        throw PrismError.historyImport
                    }
                    if let source = assignments[chat.id], let project = projectIDs[source] {
                        _ = try await session.request("thread/metadata/update", ["threadId": id, "projectId": project])
                    }
                    let title = chat.title.trimmingCharacters(in: .whitespacesAndNewlines)
                    if !title.isEmpty { _ = try await session.request("thread/name/set", ["threadId": id, "name": title]) }
                    if chat.archived { _ = try await session.request("thread/archive", ["threadId": id]) }
                }
            } catch { throw PrismError.historyImport }
            return HistoryImport(added: fresh.count, skipped: archive.chats.count - fresh.count, projects: created)
        }
    }

    private static func contains(_ root: String, _ path: String) -> Bool {
        let base = root.replacingOccurrences(of: "\\", with: "/")
        let name = path.replacingOccurrences(of: "\\", with: "/")
        return name == base || name.hasPrefix(base + "/")
    }

    private static func localFolder(_ root: String, _ local: URL, _ path: String) -> URL {
        guard contains(root, path) else { return local }
        let parts = path.replacingOccurrences(of: "\\", with: "/").dropFirst(root.count).split(separator: "/")
        var dir = local
        for part in parts {
            guard part != "..", part != ".", !part.contains("\0") else { return local }
            dir.appendPathComponent(String(part), isDirectory: true)
            guard (try? dir.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])).map({
                $0.isDirectory == true && $0.isSymbolicLink != true
            }) == true else { return local }
        }
        return dir
    }

    // Import creates fresh rollouts. Only sync may supply a verified local prefix.
    @discardableResult
    static func install(_ chat: Archive.Chat, home: URL, cwd: URL, extending: (URL, Data)? = nil) throws -> URL {
        let id = chat.id.lowercased()
        let date = chat.updated == 0 ? Date.now : Date(timeIntervalSince1970: Double(chat.updated))
        let iso = ISO8601DateFormatter()
        iso.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        let stamp = iso.string(from: date)
        var dir = home
        for component in ["sessions", String(stamp.prefix(4)), String(stamp.dropFirst(5).prefix(2)), String(stamp.dropFirst(8).prefix(2))] {
            dir.appendPathComponent(component, isDirectory: true)
            try PrivateFile.makeDirectory(dir)
        }
        let file = extending?.0 ?? dir.appendingPathComponent("rollout-\(stamp.prefix(19).replacingOccurrences(of: ":", with: "-"))-\(id).jsonl")
        let temp = file.deletingLastPathComponent().appendingPathComponent(".prism-" + UUID().uuidString)
        let fd = Darwin.open(temp.path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard fd >= 0 else { throw PrismError.unsafeFile }
        let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? handle.close(); _ = unlink(temp.path) }
        func line(_ type: String, _ payload: HistoryObject) throws {
            var bytes = try JSONSerialization.data(withJSONObject: ["type": type, "timestamp": stamp, "payload": payload] as HistoryObject,
                                                   options: [.withoutEscapingSlashes])
            bytes.append(10)
            try handle.write(contentsOf: bytes)
        }
        if let (_, previous) = extending {
            try handle.write(contentsOf: previous)
        } else {
            try line("session_meta", ["id": id, "cwd": cwd.path, "timestamp": stamp, "originator": "prism_switch",
                                  "source": "vscode", "cli_version": "0.0.0", "model_provider": "openai", "history_mode": "legacy"])
        }
        var turn: String?
        func finish() throws {
            if let turn = turn { try line("event_msg", ["type": "task_complete", "turn_id": turn]) }
        }
        for message in chat.messages {
            let user = message.role == "user"
            if user {
                try finish()
                let next = UUID().uuidString.lowercased()
                turn = next
                try line("event_msg", ["type": "task_started", "turn_id": next, "collaboration_mode_kind": "default"])
            }
            guard turn != nil else { continue }
            try line("response_item", ["type": "message", "role": message.role,
                "content": [["type": user ? "input_text" : "output_text", "text": message.text]]])
            try line("event_msg", user ? ["type": "user_message", "message": message.text, "images": [String](),
                                         "local_images": [String](), "text_elements": [String]()] :
                                        ["type": "agent_message", "message": message.text, "phase": "final_answer"])
        }
        try finish()
        try handle.synchronize()
        if let (_, previous) = extending {
            guard try PrivateFile.read(file, limit: 192 * 1024 * 1024) == previous,
                  Darwin.rename(temp.path, file.path) == 0 else { throw PrismError.changed }
        } else {
            guard renamex_np(temp.path, file.path, UInt32(RENAME_EXCL)) == 0 else { throw PrismError.changed }
        }
        return file
    }
}
