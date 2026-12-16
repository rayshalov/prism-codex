import Foundation
import PrismCore

// Interop harness runs only on empty homes prepared by Tests/history.py.
enum HistoryCheck {
    static func run() async throws {
        let home = URL(fileURLWithPath: CommandLine.arguments[2], isDirectory: true)
        let parent = home.deletingLastPathComponent()
        guard FileManager.default.fileExists(atPath: parent.appendingPathComponent(".prism-history-test").path),
              !FileManager.default.fileExists(atPath: home.appendingPathComponent("auth.json").path) else { exit(2) }
        let file = URL(fileURLWithPath: CommandLine.arguments[3])
        let runtime = try CodexRuntime.locate()
        let password = "Test Unicode перенос 🔒"
        if CommandLine.arguments[1] == "--sync" {
            let env = ProcessInfo.processInfo.environment
            let result = try await runtime.syncChats(home: home, folder: file, workspace: parent.appendingPathComponent("destination"),
                password: env["PRISM_TEST_PASSWORD"] ?? password, canImport: { env["PRISM_TEST_BUSY"] == nil })
            print("sync", result.added, result.extended, result.conflicts, result.pending)
        } else if CommandLine.arguments[1] == "--history-export" {
            let scope: HistoryScope
            switch ProcessInfo.processInfo.environment["PRISM_TEST_SELECTION"] {
            case nil: scope = .all
            case "current": scope = .current
            case let ids?: scope = .selected(Set(ids.split(separator: ",").map(String.init)))
            }
            let result = try await runtime.exportHistory(home: home, to: file, password: password, scope: scope) { _,_ in }
            print("export",result.chats,result.projects,result.empty)
        } else {
            let result = try await runtime.importHistory(home: home, from: file, password: password, choose: { _,_ in
                parent.appendingPathComponent("destination", isDirectory: true)
            }, progress: { _,_ in })
            print("import",result.added,result.skipped,result.projects)
        }
    }
}
