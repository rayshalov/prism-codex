import CommonCrypto
import CryptoKit
import Foundation
import Security

// v1: authenticated magic + 16-byte salt, then GCM nonce (12), ciphertext, tag (16).
// Only the fields of a saved ChatGPT session travel between devices.
enum Transfer {
    private static let magic = Data("PRISM\u{1}".utf8)
    static let syncMagic = Data("PRSY01".utf8)
    private static let headerSize = magic.count + 16
    static let maxBytes = 8 * 1024 * 1024
    private struct Entry: Codable {
        struct Tokens: Codable {
            let id_token: String
            let access_token: String
            let refresh_token: String
            let account_id: String?
        }
        let tokens: Tokens
        let last_refresh: String?
        let auth_mode: String?
    }

    private static func derive(_ password: String, salt: Data, magic: Data) throws -> SymmetricKey {
        let phrase = password.precomposedStringWithCanonicalMapping
        guard !phrase.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty, phrase.utf8.count <= 1024 else {
            throw magic == syncMagic ? PrismError.syncPassword : PrismError.weakPassword
        }
        if magic != syncMagic && phrase.unicodeScalars.count < 12 { throw PrismError.weakPassword }
        var bytes = [UInt8](repeating: 0, count: 32)
        defer { _ = bytes.withUnsafeMutableBytes { $0.initializeMemory(as: UInt8.self, repeating: 0) } }
        let status = phrase.withCString { text in
            salt.withUnsafeBytes { raw in
                CCKeyDerivationPBKDF(CCPBKDFAlgorithm(kCCPBKDF2), text, phrase.utf8.count,
                    raw.bindMemory(to: UInt8.self).baseAddress, salt.count,
                    CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256), 600_000, &bytes, 32)
            }
        }
        guard status == kCCSuccess else { throw PrismError.fileIO }
        return SymmetricKey(data: bytes)
    }

    static func seal(_ sessions: [Credential], password: String) throws -> Data {
        guard (1...256).contains(sessions.count) else { throw PrismError.archiveSize }
        let entries = try sessions.map { try JSONDecoder().decode(Entry.self, from: $0.data) }
        let encoder = JSONEncoder()
        encoder.outputFormatting = .withoutEscapingSlashes
        var plain = try encoder.encode(entries)
        defer { plain.resetBytes(in: 0..<plain.count) }
        guard plain.count + headerSize + 28 <= maxBytes else { throw PrismError.archiveSize }
        return try encrypt(plain, password: password, magic: magic)
    }

    // A folder can contain thousands of chats. Derive a key once per salt
    // per pass, with a fresh random GCM nonce for every individual write.
    struct ChatKeys {
        private static let magic = Data("PRCH02".utf8)
        private var keys: [Data: SymmetricKey] = [:]
        private var current: Data?

        private mutating func key(_ header: Data, password: String) throws -> SymmetricKey {
            if let cached = keys[header] { return cached }
            guard keys.count < 32 else { throw PrismError.historySize }
            let key = try derive(password, salt: header.suffix(16), magic: syncMagic)
            keys[header] = key
            current = header
            return key
        }

        mutating func decrypt(_ file: Data, password: String) throws -> Data {
            guard file.starts(with: Self.magic), file.count > headerSize + 28 else { throw PrismError.invalidArchive }
            let key = try key(file.prefix(headerSize), password: password)
            return try Transfer.decrypt(file, key: key)
        }

        mutating func encrypt(_ plain: Data, password: String) throws -> Data {
            let header = try current ?? randomHeader(Self.magic)
            let key = try key(header, password: password)
            return try Transfer.encrypt(plain, header: header, key: key)
        }
    }

    private static func randomHeader(_ magic: Data) throws -> Data {
        var salt = [UInt8](repeating: 0, count: 16)
        guard SecRandomCopyBytes(kSecRandomDefault, 16, &salt) == errSecSuccess else { throw PrismError.fileIO }
        return magic + Data(salt)
    }

    static func encrypt(_ plain: Data, password: String, magic: Data) throws -> Data {
        let header = try randomHeader(magic)
        let key = try derive(password, salt: header.suffix(16), magic: magic)
        return try encrypt(plain, header: header, key: key)
    }

    private static func encrypt(_ plain: Data, header: Data, key: SymmetricKey) throws -> Data {
        guard let box = try AES.GCM.seal(plain, using: key, authenticating: header).combined else { throw PrismError.fileIO }
        return header + box
    }

    static func open(_ file: Data, password: String) throws -> [Credential] {
        var plain = try decrypt(file, password: password, magic: magic, limit: maxBytes)
        defer { plain.resetBytes(in: 0..<plain.count) }
        do {
            let entries = try JSONDecoder().decode([Entry].self, from: plain)
            guard (1...256).contains(entries.count) else { throw PrismError.invalidArchive }
            let encoder = JSONEncoder()
            encoder.outputFormatting = .withoutEscapingSlashes
            let items = try entries.map { try Credential(encoder.encode($0)) }
            guard Set(items.map { $0.identity.id }).count == items.count else { throw PrismError.invalidArchive }
            return items
        } catch { throw PrismError.invalidArchive }
    }

    static func decrypt(_ file: Data, password: String, magic: Data, limit: Int) throws -> Data {
        guard file.starts(with: magic), file.count > headerSize + 28, file.count <= limit else {
            throw PrismError.invalidArchive
        }
        let header = file.prefix(headerSize)
        let key = try derive(password, salt: header.suffix(16), magic: magic)
        return try decrypt(file, key: key)
    }

    private static func decrypt(_ file: Data, key: SymmetricKey) throws -> Data {
        let header = file.prefix(headerSize)
        do {
            let box = try AES.GCM.SealedBox(combined: file.dropFirst(headerSize))
            return try AES.GCM.open(box, using: key, authenticating: header)
        } catch { throw PrismError.invalidArchive }
    }
}
