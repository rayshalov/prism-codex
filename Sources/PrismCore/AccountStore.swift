import CryptoKit
import Darwin
import Foundation

public struct Profile: Codable, Identifiable, Equatable, Sendable {
    public let identity: AccountIdentity
    public let savedAt: Date
    public var id: String { identity.id }
    public init(identity: AccountIdentity, savedAt: Date = .now) {
        self.identity = identity
        self.savedAt = savedAt
    }
}

public struct Snapshot: Sendable {
    public let profiles: [Profile]
    public let active: AccountIdentity?
    public let activeUnsupported: Bool
}

final class Lease {
    let fd: Int32
    init(at path: URL) throws {
        try PrivateFile.makeDirectory(path.deletingLastPathComponent())
        fd = Darwin.open(path.path, O_RDWR | O_CREAT | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard fd >= 0 else { throw PrismError.unsafeFile }
        var info = stat()
        guard Darwin.fstat(fd, &info) == 0, info.st_mode & S_IFMT == S_IFREG,
              info.st_uid == geteuid(), info.st_nlink == 1 else {
            Darwin.close(fd)
            throw PrismError.unsafeFile
        }
        guard flock(fd, LOCK_EX | LOCK_NB) == 0 else {
            Darwin.close(fd)
            throw PrismError.busy
        }
    }
    deinit { Darwin.close(fd) }
}

public actor AccountStore {
    public nonisolated let home: URL
    private let root: URL
    private let secrets: any SecretStore
    private var auth: URL { home.appendingPathComponent("auth.json") }
    private var registry: URL { root.appendingPathComponent("profiles.json") }
    private var lock: URL { root.appendingPathComponent(".lock") }

    public init(home: URL, root: URL, secrets: any SecretStore = Keychain()) {
        self.home = home
        self.root = root
        self.secrets = secrets
    }

    public func snapshot(rememberKnown: Bool = false) throws -> Snapshot {
        let lease = rememberKnown ? try Lease(at: lock) : nil
        defer { withExtendedLifetime(lease) {} }
        let profiles = try readRegistry().profiles
        let bytes = try PrivateFile.read(auth)
        let current = bytes.flatMap { try? Credential($0) }
        let active = current?.identity
        if rememberKnown, let current, profiles.contains(where: { $0.id == current.identity.id }) {
            let id = current.identity.id
            let previous = try secrets.load(id)
            if previous != bytes, (try? previous.map { try Credential($0).newer(than: current) }) != true {
                guard try PrivateFile.read(auth) == bytes else { throw PrismError.changed }
                try secrets.save(current.data, id: id)
            }
        }
        return Snapshot(profiles: profiles, active: active, activeUnsupported: bytes != nil && active == nil)
    }

    public func importCurrent() throws -> Profile {
        let lease = try Lease(at: lock)
        defer { withExtendedLifetime(lease) {} }
        guard let bytes = try PrivateFile.read(auth) else { throw PrismError.noCredential }
        return try register(Credential(bytes), fromCurrent: true)
    }

    public func save(_ credential: Credential) throws -> Profile {
        let lease = try Lease(at: lock)
        defer { withExtendedLifetime(lease) {} }
        return try register(credential)
    }

    // This local marker is never transferred with a profile.
    private func localKey(_ id: String) -> String { "local-browser-" + id }

    public func saveBrowserLogin(_ credential: Credential) throws {
        let lease = try Lease(at: lock)
        defer { withExtendedLifetime(lease) {} }
        let profile = try register(credential)
        try secrets.save(Data(SHA256.hash(data: credential.data)), id: localKey(profile.id))
    }

    public func validateTarget(_ id: String) throws {
        _ = try savedCredential(id)
    }

    public func credentialForUsage(_ id: String) throws -> Credential {
        if let bytes = try PrivateFile.read(auth), let active = try? Credential(bytes), active.identity.id == id {
            return active
        }
        return try savedCredential(id)
    }

    // A login dedicated to quota reads stays in the local Keychain. It is
    // never selected for switching, and never included in a .prism transfer.
    private func limitKey(_ id: String) -> String { "limits-" + id }

    private func checkLimitLogin(_ credential: Credential, id: String) throws {
        guard credential.identity.id == id, !credential.sharesLogin(with: try savedCredential(id)) else {
            throw PrismError.verification
        }
        if let bytes = try PrivateFile.read(auth), let active = try? Credential(bytes),
           credential.sharesLogin(with: active) { throw PrismError.verification }
    }

    public func connectLimits(_ credential: Credential, id: String) throws {
        let lease = try Lease(at: lock)
        defer { withExtendedLifetime(lease) {} }
        try checkLimitLogin(credential, id: id)
        try secrets.save(credential.data, id: limitKey(id))
    }

    public func usage(_ id: String, runtime: CodexRuntime) async throws -> UsageLimits {
        let first = try credentialForUsage(id)
        do { return try await runtime.usage(for: first) }
        catch PrismError.usageReauthentication {
            // Codex can rotate the active access token while a request is in
            // flight. A newer browser login may also be saved for this ID.
            var tried = Set([first.accessToken])
            let current = try credentialForUsage(id)
            let saved = try? savedCredential(id)
            for credential in [current, saved].compactMap({ $0 }) where tried.insert(credential.accessToken).inserted {
                do { return try await runtime.usage(for: credential) }
                catch PrismError.usageReauthentication { continue }
            }
        }
        try Task.checkCancellation()
        // The ID comes from a successfully parsed Credential, not a path.
        let guardFile = root.appendingPathComponent("usage-\(first.identity.id).lock")
        let usageLease = try Lease(at: guardFile)
        defer { withExtendedLifetime(usageLease) {} }
        let separate = try secrets.load(limitKey(id))
        let key = separate == nil ? id : limitKey(id)
        let original: Data
        if let separate {
            original = separate
            try checkLimitLogin(Credential(original), id: id)
        } else {
            guard first.data == (try savedCredential(id)).data,
                  try secrets.load(localKey(id)) == Data(SHA256.hash(data: first.data)) else {
                throw PrismError.usageReauthentication
            }
            if let bytes = try PrivateFile.read(auth) {
                guard let active = try? Credential(bytes), active.identity.id != id else {
                    throw PrismError.usageReauthentication
                }
            }
            original = first.data
        }
        let local = try Credential(original)
        let staging = try runtime.temporaryHome()
        defer { try? FileManager.default.removeItem(at: staging) }
        let path = staging.appendingPathComponent("auth.json")
        try PrivateFile.write(original, to: path, replacing: nil)
        let result: Result<UsageLimits, Error>
        do { result = .success(try await runtime.localUsage(home: staging, expected: local.identity)) }
        catch { result = .failure(error) }

        // Codex can rotate a token before a later request fails or is cancelled.
        guard let updated = try PrivateFile.read(path) else { throw PrismError.usageReauthentication }
        let lease = try Lease(at: lock)
        defer { withExtendedLifetime(lease) {} }
        guard try secrets.load(key) == original else { throw PrismError.changed }
        if updated != original {
            let refreshed = try Credential(updated)
            guard refreshed.identity.id == id else { throw PrismError.verification }
            if separate != nil { try checkLimitLogin(refreshed, id: id) }
            try secrets.save(updated, id: key)
            if separate == nil { try secrets.save(Data(SHA256.hash(data: updated)), id: localKey(id)) }
        }
        return try result.get()
    }

    public func remove(_ id: String) throws {
        let lease = try Lease(at: lock)
        defer { withExtendedLifetime(lease) {} }
        let snapshot = try snapshot()
        guard snapshot.active?.id != id else { throw PrismError.busy }
        let original = try readRegistry()
        guard original.profiles.contains(where: { $0.id == id }) else { throw PrismError.profileMissing }
        let remaining = original.profiles.filter { $0.id != id }
        let updated = try saveRegistry(remaining, replacing: original.bytes)
        do {
            try secrets.remove(localKey(id))
            try secrets.remove(limitKey(id))
            try secrets.remove(id)
        }
        catch {
            if let previous = original.bytes {
                try PrivateFile.write(previous, to: registry, replacing: updated)
            }
            throw error
        }
    }

    @discardableResult
    public func activate(_ id: String, verify: @Sendable (AccountIdentity) async throws -> Void) async throws -> AccountIdentity {
        let lease = try Lease(at: lock)
        defer { withExtendedLifetime(lease) {} }
        let candidate = try savedCredential(id)
        let previous = try PrivateFile.read(auth)
        if let previous = previous {
            let current = try Credential(previous)
            if current.identity.id == id { return current.identity }
            _ = try register(current, fromCurrent: true)
        }

        try Task.checkCancellation()
        try PrivateFile.write(candidate.data, to: auth, replacing: previous)
        do {
            try await verify(candidate.identity)
            try Task.checkCancellation()
            guard let bytes = try PrivateFile.read(auth), try Credential(bytes).identity.id == id
            else { throw PrismError.verification }
            return candidate.identity
        } catch {
            let failure = error
            do {
                if let previous = previous {
                    try PrivateFile.write(previous, to: auth, replacing: candidate.data)
                } else {
                    try PrivateFile.remove(auth, matching: candidate.data)
                }
            } catch { throw PrismError.rollback }
            throw failure
        }
    }

    private func savedCredential(_ id: String) throws -> Credential {
        guard try readRegistry().profiles.contains(where: { $0.id == id }),
              let bytes = try secrets.load(id) else { throw PrismError.profileMissing }
        let credential = try Credential(bytes)
        guard credential.identity.id == id else { throw PrismError.verification }
        return credential
    }

    private func register(_ credential: Credential, fromCurrent: Bool = false) throws -> Profile {
        let original = try readRegistry()
        let profile = Profile(identity: credential.identity)
        let existed = original.profiles.contains(where: { $0.id == profile.id })
        if fromCurrent, existed {
            let saved = try savedCredential(profile.id)
            if saved.newer(than: credential) { return Profile(identity: saved.identity) }
        }
        try secrets.save(credential.data, id: profile.id)
        do {
            let profiles = original.profiles.filter { $0.id != profile.id } + [profile]
            _ = try saveRegistry(profiles, replacing: original.bytes)
            return profile
        } catch {
            if !existed { try? secrets.remove(profile.id) }
            throw error
        }
    }

    private func readRegistry() throws -> (profiles: [Profile], bytes: Data?) {
        guard let bytes = try PrivateFile.read(registry) else { return ([], nil) }
        guard let profiles = try? JSONDecoder().decode([Profile].self, from: bytes) else { throw PrismError.fileIO }
        return (profiles.sorted { $0.savedAt > $1.savedAt }, bytes)
    }

    private func saveRegistry(_ profiles: [Profile], replacing expected: Data?) throws -> Data {
        let bytes = try JSONEncoder().encode(profiles)
        try PrivateFile.write(bytes, to: registry, replacing: expected)
        return bytes
    }
}

extension AccountStore {
    public func exportProfiles(ids: [String], to url: URL, password: String) throws {
        guard url.pathExtension.lowercased() == "prism", Set(ids).count == ids.count else { throw PrismError.unsafeFile }
        let lease = try Lease(at: lock)
        defer { withExtendedLifetime(lease) {} }
        let saved = Set(try readRegistry().profiles.map(\.id))
        guard Set(ids).isSubset(of: saved) else { throw PrismError.changed }
        let current = try PrivateFile.read(auth).flatMap { try? Credential($0) }
        let sessions = try ids.map { id -> Credential in
            let saved = try savedCredential(id)
            if let current, current.identity.id == id, !saved.newer(than: current) { return current }
            return saved
        }
        let encrypted = try Transfer.seal(sessions, password: password)
        let previous = try PrivateFile.read(url, limit: Transfer.maxBytes)
        try PrivateFile.write(encrypted, to: url, replacing: previous, limit: Transfer.maxBytes)
    }

    public func importProfiles(from url: URL, password: String) throws -> (added: Int, skipped: Int) {
        guard let file = try PrivateFile.read(url, limit: Transfer.maxBytes) else { throw PrismError.fileIO }
        let sessions = try Transfer.open(file, password: password)
        let lease = try Lease(at: lock)
        defer { withExtendedLifetime(lease) {} }
        let original = try readRegistry()
        let existing = Set(original.profiles.map(\.id))
        let current = try PrivateFile.read(auth).flatMap { try? Credential($0) }
        let fresh = sessions.filter { !existing.contains($0.identity.id) }.map { item -> Credential in
            if let current = current, current.identity.id == item.identity.id { return current }
            return item
        }
        guard !fresh.isEmpty else { return (0, sessions.count) }
        let now = Date()
        let added = fresh.map { Profile(identity: $0.identity, savedAt: now) }
        var written: [String] = []
        do {
            for item in fresh {
                let id = item.identity.id
                guard try secrets.load(id) == nil else { throw PrismError.changed }
                try secrets.save(item.data, id: id)
                written.append(id)
            }
            _ = try saveRegistry(added + original.profiles, replacing: original.bytes)
        } catch {
            var failed = false
            for id in written {
                do { try secrets.remove(id) } catch { failed = true }
            }
            if failed { throw PrismError.transferRollback }
            throw error
        }
        return (fresh.count, sessions.count - fresh.count)
    }
}
