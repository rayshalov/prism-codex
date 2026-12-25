import CoreFoundation
import Foundation

public struct UsageWindow: Equatable, Sendable, Codable {
    public let remainingPercent: Double
    public let resetsAt: Date?

    public init(remainingPercent: Double, resetsAt: Date?) {
        self.remainingPercent = remainingPercent
        self.resetsAt = resetsAt
    }
}

public struct UsageLimits: Equatable, Sendable, Codable {
    public let fiveHours: UsageWindow?
    public let week: UsageWindow?
    public let plan: String?

    public init(fiveHours: UsageWindow?, week: UsageWindow?, plan: String? = nil) {
        self.plan = plan
        self.fiveHours = fiveHours
        self.week = week
    }

    public func validWindows(at date: Date) -> UsageLimits? {
        func usable(_ window: UsageWindow?, duration: TimeInterval) -> UsageWindow? {
            guard let window = window, let reset = window.resetsAt, (0...100).contains(window.remainingPercent),
                  reset > date, reset.timeIntervalSince(date) <= duration + 300 else { return nil }
            return window
        }
        let hours = usable(fiveHours, duration: 5 * 3600)
        let weekly = usable(week, duration: 7 * 86400)
        guard hours != nil || weekly != nil else { return nil }
        return UsageLimits(fiveHours: hours, week: weekly, plan: plan)
    }

    static func decode(_ result: [String: Any]) throws -> UsageLimits {
        let buckets = result["rateLimitsByLimitId"] as? [String: Any]
        let legacy = result["rateLimits"] as? [String: Any]
        let legacyID = legacy?["limitId"] as? String
        let fallback = legacyID == nil || legacyID == "codex" ? legacy : nil
        guard let codex = buckets?["codex"] as? [String: Any] ?? fallback else {
            if result.keys.contains("rateLimits") || result.keys.contains("rateLimitsByLimitId") {
                return UsageLimits(fiveHours: nil, week: nil)
            }
            throw PrismError.runtimeFailed
        }

        var windows: [Int: UsageWindow] = [:]
        for name in ["primary", "secondary"] {
            guard let value = codex[name] as? [String: Any],
                  let duration = number(value["windowDurationMins"] ?? value["durationMinutes"]),
                  duration == 300 || duration == 10_080,
                  let used = number(value["usedPercent"]), used >= 0 else { continue }
            let reset = number(value["resetsAt"]).flatMap {
                $0 > 0 && $0 < 253_402_300_800 ? Date(timeIntervalSince1970: $0) : nil
            }
            let key = Int(duration)
            if windows[key] == nil {
                windows[key] = UsageWindow(remainingPercent: max(0, 100 - used), resetsAt: reset)
            }
        }
        let plan = planName(codex["planType"]) ?? planName(fallback?["planType"])
        return UsageLimits(fiveHours: windows[300], week: windows[10_080], plan: plan)
    }

    private static func planName(_ value: Any?) -> String? {
        guard let name = (value as? String)?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased(),
              !name.isEmpty, name != "unknown" else { return nil }
        return name
    }

    private static func number(_ value: Any?) -> Double? {
        guard let number = value as? NSNumber,
              CFGetTypeID(number) != CFBooleanGetTypeID(), number.doubleValue.isFinite else { return nil }
        return number.doubleValue
    }
}
