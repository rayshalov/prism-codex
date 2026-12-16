import Foundation
import CryptoKit

public struct SyncReport: Sendable {
    public var sent = 0, added = 0, extended = 0, conflicts = 0, pending = 0
    public var summary: String {
        if pending > 0 { return "Отправлено — \(sent). Ожидают импорта — \(pending). Закрой Codex и повтори синхронизацию." }
        return "Отправлено — \(sent) · новых — \(added) · продолжений — \(extended) · расхождений — \(conflicts)"
    }
}

// This index stays on the device. Only byte-identical replicas created by this
// installation can receive a suffix. Native rollouts remain owned by Codex.
private struct Replica: Codable {
    let root: String
    var path: String?
    var digest: Data?
    var size: Int?

    mutating func record(_ file: URL) throws {
        guard let data = try PrivateFile.read(file, limit: 192 * 1024 * 1024) else { throw PrismError.fileIO }
        path = file.path
        digest = Data(SHA256.hash(data: data))
        size = data.count
    }

    func unchanged(home: URL, id: String) throws -> (URL, Data)? {
        guard let path = path, let digest = digest else { return nil }
        let url = URL(fileURLWithPath: path).resolvingSymlinksInPath()
        guard url.path == path, path.hasPrefix(home.appendingPathComponent("sessions").path + "/"),
              url.lastPathComponent.hasSuffix("-" + id + ".jsonl"),
              let data = try PrivateFile.read(url, limit: 192 * 1024 * 1024),
              let size = size, size >= 0, size <= data.count, data.last == 10,
              Data(SHA256.hash(data: data.prefix(size))) == digest else { return nil }
        // Opening a thread can append settings without adding a message.
        for line in data.dropFirst(size).split(separator: 10) {
            guard let item = try? JSONSerialization.jsonObject(with: Data(line)) as? HistoryObject,
                  item["type"] as? String == "event_msg",
                  (item["payload"] as? HistoryObject)?["type"] as? String == "thread_settings_applied"
            else { return nil }
        }
        return (url, data)
    }
}

private struct SyncIndex: Codable {
    var device = UUID().uuidString.lowercased()
    var replicas: [String: Replica] = [:]
}

private extension Archive.Chat {
    var family: String { root ?? id }
    func covers(_ other: Self) -> Bool {
        family == other.family && messages.starts(with: other.messages, by: {
            $0.role == $1.role && $0.text.utf8.elementsEqual($1.text.utf8)
        })
    }

    func portable(root: String) -> Self {
        .init(id: id.lowercased(), title: title, cwd: "", project: "", updated: updated,
              archived: archived, messages: messages, root: root)
    }
}

private enum SyncFolder {
    static let limit = 65 * 1024 * 1024

    static func label(_ platform: String, _ id: String) -> String {
        platform + " " + id.prefix(4).uppercased()
    }

    // Keep independent writers on different paths, even for the same thread.
    static func name(device: String, chat: Archive.Chat) -> String {
        let digest = SHA256.hash(data: Data((device + "/" + chat.id.lowercased()).utf8))
        return "prism-" + digest.map { String(format: "%02x", $0) }.joined() + ".prismchat"
    }

    static func decode(_ plain: Data) throws -> Archive {
        let archive = try Archive.decode(plain)
        guard let device = archive.device, UUID(uuidString: device) != nil,
              ["Mac", "Windows", "Linux"].contains(archive.platform ?? ""),
              archive.projects.isEmpty, archive.chats.allSatisfy({
                  $0.project.isEmpty && $0.cwd.isEmpty && $0.messages.first?.role == "user" &&
                  $0.messages.allSatisfy { !$0.text.isEmpty } &&
                  UUID(uuidString: $0.family)?.uuidString.lowercased() == $0.family
              }) else { throw PrismError.invalidArchive }
        return archive
    }

    static func encode(_ archive: Archive) throws -> Data {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        let bytes = try encoder.encode(archive)
        guard bytes.count <= 64 * 1024 * 1024 else { throw PrismError.historySize }
        return bytes
    }
}

extension CodexRuntime {
    public func syncChats(home: URL, folder: URL, workspace: URL, password: String,
                          canImport: @Sendable () async -> Bool) async throws -> SyncReport {
        let fs = FileManager.default
        let home = home.standardizedFileURL.resolvingSymlinksInPath()
        let folder = folder.standardizedFileURL.resolvingSymlinksInPath()
        guard try folder.resourceValues(forKeys: [.isDirectoryKey]).isDirectory == true,
              folder != home, !folder.path.hasPrefix(home.path + "/") else { throw PrismError.unsafeFile }
        let lock = try Lease(at: home.appendingPathComponent(".prism-sync.lock"))
        defer { withExtendedLifetime(lock) {} }
        let state = home.appendingPathComponent(".prism-sync.json")
        var disk = try PrivateFile.read(state, limit: 8 * 1024 * 1024)
        var index = try disk.map { try JSONDecoder().decode(SyncIndex.self, from: $0) } ?? SyncIndex()
        guard UUID(uuidString: index.device) != nil else { throw PrismError.invalidArchive }
        func save() throws {
            let bytes = try JSONEncoder().encode(index)
            try PrivateFile.write(bytes, to: state, replacing: disk, limit: 8 * 1024 * 1024)
            disk = bytes
        }
        // Authenticate the entire folder before publishing or importing anything.
        // Old per-device snapshots remain read-only baselines during migration.
        var keys = Transfer.ChatKeys()
        var previous: [String: Data] = [:]
        var published: [String: [Archive.Chat]] = [:]
        var incoming: [(Archive.Chat, String)] = []
        let files = try fs.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)
            .filter { $0.lastPathComponent.hasPrefix("prism-") && ["prismsync", "prismchat"].contains($0.pathExtension) }
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
        let legacyCount = files.filter { $0.pathExtension == "prismsync" }.count
        var count = files.count - legacyCount
        guard legacyCount <= 32, count <= 16384 else { throw PrismError.historySize }
        var total = 0
        for file in files {
            try Task.checkCancellation()
            guard let data = try PrivateFile.read(file, limit: SyncFolder.limit) else { throw PrismError.fileIO }
            total += data.count
            guard total <= 256 * 1024 * 1024 else { throw PrismError.historySize }
            let legacy = file.pathExtension == "prismsync"
            var plain = try legacy
                ? Transfer.decrypt(data, password: password, magic: Transfer.syncMagic, limit: SyncFolder.limit)
                : keys.decrypt(data, password: password)
            defer { plain.resetBytes(in: 0..<plain.count) }
            let archive = try SyncFolder.decode(plain)
            guard let platform = archive.platform, let device = archive.device else { throw PrismError.invalidArchive }
            if !legacy {
                guard archive.chats.count == 1, file.lastPathComponent == SyncFolder.name(device: device, chat: archive.chats[0])
                else { throw PrismError.invalidArchive }
                if device == index.device { previous[file.lastPathComponent] = data }
            }
            let origin = SyncFolder.label(platform, device)
            for chat in archive.chats {
                published[chat.family, default: []].append(chat)
                if device != index.device { incoming.append((chat, origin)) }
            }
        }

        let local = try await collectHistory(home: home, scope: .all) { _,_ in }
        var known = local.chats.map { chat in
            chat.portable(root: index.replicas[chat.id.lowercased()]?.root ?? chat.id.lowercased())
        }
        if disk == nil { try save() }
        var report = SyncReport()
        // Compare messages across all writers. An imported replica may have a
        // new local ID, title or timestamp and must not echo back to the sender.
        for chat in known.sorted(by: { $0.messages.count > $1.messages.count }) {
            try Task.checkCancellation()
            guard chat.messages.first?.role == "user",
                  published[chat.family]?.contains(where: { $0.covers(chat) }) != true else { continue }
            let name = SyncFolder.name(device: index.device, chat: chat)
            let snapshot = Archive(version: 1, projects: [], chats: [chat], device: index.device, platform: "Mac")
            var plain = try SyncFolder.encode(snapshot)
            defer { plain.resetBytes(in: 0..<plain.count) }
            let bytes = try keys.encrypt(plain, password: password)
            let old = previous[name]
            total += bytes.count - (old?.count ?? 0)
            if old == nil { count += 1 }
            guard count <= 16384, total <= 256 * 1024 * 1024 else { throw PrismError.historySize }
            try PrivateFile.write(bytes, to: folder.appendingPathComponent(name), replacing: old, limit: SyncFolder.limit)
            published[chat.family, default: []].append(chat)
            report.sent += 1
        }
        var idle = await canImport()
        var lastCheck = ProcessInfo.processInfo.systemUptime
        var changes: [(Archive.Chat, String?)] = []
        var renames: [String: String] = [:]
        var origins: [String: String] = [:]
        let here = SyncFolder.label("Mac", index.device)
        // Process the longest heads first. An older snapshot can never roll a chat back.
        for (remote, origin) in incoming.sorted(by: { $0.0.messages.count > $1.0.messages.count }) {
            try Task.checkCancellation()
            let family = known.filter { $0.family == remote.family }
            if family.contains(where: { $0.covers(remote) }) { continue }
            if idle && ProcessInfo.processInfo.systemUptime - lastCheck > 1 {
                idle = await canImport()
                lastCheck = ProcessInfo.processInfo.systemUptime
            }
            guard idle else { report.pending += 1; known.append(remote); continue }
            let heads = family.filter { branch in
                !family.contains { $0.messages.count > branch.messages.count && $0.covers(branch) }
            }
            let prefix = heads.filter { remote.covers($0) }.max { $0.messages.count < $1.messages.count }
            let conflict = !family.isEmpty && prefix == nil
            let baseTitle = remote.title.components(separatedBy: " · Prism [").first ?? remote.title
            let title = family.isEmpty ? remote.title : baseTitle + " · Prism [" + origin + "]"
            let parent = local.chats.first { $0.id == (prefix ?? family.first)?.id }
            let id = family.isEmpty && !known.contains(where: { $0.id == remote.family })
                ? remote.family : UUID().uuidString.lowercased()
            let chat = Archive.Chat(id: id, title: title, cwd: "", project: "", updated: remote.updated,
                                    archived: remote.archived, messages: remote.messages, root: remote.family)
            if let prior = prefix, !prior.archived, !remote.archived,
               remote.messages[prior.messages.count].role == "user",
               let expected = try index.replicas[prior.id]?.unchanged(home: home, id: prior.id) {
                let tail = Archive.Chat(id: prior.id, title: prior.title, cwd: "", project: "", updated: remote.updated,
                                        archived: false, messages: Array(remote.messages.dropFirst(prior.messages.count)))
                let file = try Self.install(tail, home: home, cwd: workspace, extending: expected)
                try index.replicas[prior.id]?.record(file)
                try save()
                report.extended += 1
                known.removeAll { $0.id == prior.id }
                known.append(Archive.Chat(id: prior.id, title: prior.title, cwd: "", project: "", updated: remote.updated,
                                          archived: false, messages: remote.messages, root: remote.family))
            } else {
                let localDir = parent.flatMap { $0.cwd.hasPrefix("/") && fs.fileExists(atPath: $0.cwd) ?
                    URL(fileURLWithPath: $0.cwd, isDirectory: true) : nil } ?? workspace
                guard fs.fileExists(atPath: localDir.path) else { throw PrismError.fileIO }
                index.replicas[id] = Replica(root: remote.family)
                try save()
                let file = try Self.install(chat, home: home, cwd: localDir)
                try index.replicas[id]?.record(file)
                try save()
                changes.append((chat, parent?.project))
                if conflict {
                    report.conflicts += 1
                    for branch in heads where !branch.title.contains(" · Prism [") {
                        renames[branch.id] = branch.title + " · Prism [" + (origins[branch.id] ?? here) + "]"
                    }
                } else if prefix != nil { report.extended += 1 }
                else { report.added += 1 }
                origins[id] = origin
                known.append(chat)
            }
        }
        if !changes.isEmpty {
            try await connected(home: home, mode: .history) { session in
                for (chat, project) in changes {
                    let result = try await session.request("thread/read", ["threadId": chat.id])
                    guard (result["thread"] as? HistoryObject)?["id"] as? String == chat.id else { throw PrismError.historyImport }
                    if let project = project, !project.isEmpty {
                        _ = try await session.request("thread/metadata/update", ["threadId": chat.id, "projectId": project])
                    }
                    _ = try await session.request("thread/name/set", ["threadId": chat.id, "name": chat.title])
                    if chat.archived { _ = try await session.request("thread/archive", ["threadId": chat.id]) }
                }
                for (id, name) in renames {
                    _ = try await session.request("thread/name/set", ["threadId": id, "name": name])
                }
            }
        }
        return report
    }
}
