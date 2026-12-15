import Foundation

/// A local time of day (like .NET `TimeOnly`), e.g. 02:00. Saved as "HH:mm:ss" like Haul for Windows (seconds after
/// midnight as a number are read too, the Mac app's old `scheduleTime` form). Used by queue schedules, the
/// synchronization schedule and grabber projects.
public struct TimeOfDay: Codable, Hashable, Comparable, Sendable {
    public var hour: Int
    public var minute: Int
    public var second: Int

    /// Out-of-range values are clamped (hour 0–23, minute and second 0–59).
    public init(hour: Int, minute: Int = 0, second: Int = 0) {
        self.hour = min(max(hour, 0), 23)
        self.minute = min(max(minute, 0), 59)
        self.second = min(max(second, 0), 59)
    }

    public init(secondsAfterMidnight s: Int) {
        let v = ((s % 86_400) + 86_400) % 86_400
        self.init(hour: v / 3600, minute: v / 60 % 60, second: v % 60)
    }
    public var secondsAfterMidnight: Int { hour * 3600 + minute * 60 + second }

    public static func < (a: TimeOfDay, b: TimeOfDay) -> Bool { a.secondsAfterMidnight < b.secondsAfterMidnight }

    /// This time on the day of `day` in the calendar's time zone (nil only for impossible values).
    public func on(_ day: Date, calendar: Calendar) -> Date? {
        calendar.date(bySettingHour: hour, minute: minute, second: second, of: day)
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.singleValueContainer()
        if let seconds = try? c.decode(Int.self) { self.init(secondsAfterMidnight: seconds); return }
        let text = try c.decode(String.self)
        let parts = text.split(separator: ":").map { Int(Double($0) ?? -1) }
        guard parts.count >= 2, parts.allSatisfy({ $0 >= 0 }) else {
            throw DecodingError.dataCorrupted(.init(codingPath: decoder.codingPath, debugDescription: "Not a time: \(text)"))
        }
        self.init(hour: parts[0], minute: parts[1], second: parts.count > 2 ? parts[2] : 0)
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.singleValueContainer()
        try c.encode(String(format: "%02d:%02d:%02d", hour, minute, second))
    }
}

/// Days of the week, numbered like .NET `DayOfWeek` (Sunday = 0). Saved by name ("Monday") like Haul for Windows;
/// numbers are read too.
public enum Weekday: Int, Codable, CaseIterable, Sendable {
    case sunday = 0, monday, tuesday, wednesday, thursday, friday, saturday

    /// The weekday of a date in the calendar's time zone.
    public init(of date: Date, calendar: Calendar) { self.init(calendarWeekday: calendar.component(.weekday, from: date)) }

    /// From `Calendar`'s weekday number (1 = Sunday).
    public init(calendarWeekday: Int) { self = Weekday(rawValue: ((calendarWeekday - 1) % 7 + 7) % 7) ?? .sunday }

    public static let weekdays: [Weekday] = [.monday, .tuesday, .wednesday, .thursday, .friday]

    /// "Monday".
    public var name: String { ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"][rawValue] }

    public init(from decoder: Decoder) throws {
        let c = try decoder.singleValueContainer()
        if let n = try? c.decode(Int.self), let day = Weekday(rawValue: n) { self = day; return }
        let text = try c.decode(String.self).lowercased()
        guard let day = Weekday.allCases.first(where: { $0.name.lowercased() == text }) else {
            throw DecodingError.dataCorrupted(.init(codingPath: decoder.codingPath, debugDescription: "Not a day: \(text)"))
        }
        self = day
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.singleValueContainer()
        try c.encode(name)
    }
}
