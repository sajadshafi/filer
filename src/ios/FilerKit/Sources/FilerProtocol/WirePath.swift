import Foundation

/// Rules for transfer-relative paths. The same rules apply whatever the receiving OS is.
///
/// Everything here works on UTF-8 bytes or Unicode scalars, never on `Character`: Swift would merge
/// "/" with a following combining mark into one character and so miss the separator, and `==` on strings
/// treats differently normalized text as equal.
public enum WirePath {
    /// Returns the path components, or throws `unsafePath`.
    @discardableResult
    public static func parse(_ path: String) throws -> [String] {
        guard (1...Limits.maxPathBytes).contains(path.utf8.count) else {
            throw unsafe("Path length is out of range.")
        }
        let components = path.utf8.split(separator: UInt8(ascii: "/"), omittingEmptySubsequences: false)
            .map { String(Substring($0)) }
        guard components.count <= Limits.maxPathDepth else { throw unsafe("Path is nested too deeply.") }
        for component in components { try validate(component) }
        guard Array(path.precomposedStringWithCanonicalMapping.utf8) == Array(path.utf8) else {
            throw unsafe("Path is not NFC-normalized.")
        }
        return components
    }

    /// Key under which two paths would land on the same file on a case-insensitive filesystem.
    public static func collisionKey(_ path: String) -> String {
        path.precomposedStringWithCanonicalMapping.uppercased()
    }

    /// Turns any local file name into a valid component.
    public static func sanitize(_ name: String) -> String {
        var scalars = Array(name.precomposedStringWithCanonicalMapping.unicodeScalars.map {
            isForbidden($0) || $0 == "/" ? Unicode.Scalar("_") : $0
        })
        func text() -> String {
            var view = String.UnicodeScalarView()
            view.append(contentsOf: scalars)
            return String(view)
        }
        // Shorten the stem, so a long name keeps its extension.
        let dot = scalars.lastIndex(of: ".").flatMap { $0 > 0 && scalars.count - $0 <= 16 ? $0 : nil }
        let suffix = dot.map { Array(scalars[$0...]) } ?? []
        scalars.removeLast(suffix.count)
        let room = Limits.maxPathComponentBytes - 8 - suffix.reduce(0) { $0 + UTF8.width($1) } // 8 for " (9999)"
        while scalars.reduce(0, { $0 + UTF8.width($1) }) > room { scalars.removeLast() }
        scalars += suffix
        while let last = scalars.last, last == "." || last == " " { scalars.removeLast() }
        if scalars.isEmpty { scalars = ["_"] }
        if isReserved(text()) { scalars.insert("_", at: 0) }
        return text().precomposedStringWithCanonicalMapping
    }

    private static func validate(_ component: String) throws {
        let scalars = component.unicodeScalars
        guard let last = scalars.last, component != ".", component != ".." else {
            throw unsafe("Path has an empty or relative component.")
        }
        guard component.utf8.count <= Limits.maxPathComponentBytes else {
            throw unsafe("Path component is too long.")
        }
        guard last != ".", last != " " else { throw unsafe("Path component ends with a dot or space.") }
        guard !scalars.contains(where: isForbidden) else { throw unsafe("Path contains a forbidden character.") }
        guard !isReserved(component) else { throw unsafe("Path uses a reserved name.") }
    }

    private static func isForbidden(_ scalar: Unicode.Scalar) -> Bool {
        switch scalar.value {
        case 0..<0x20, 0x7F...0x9F: true
        case 0x200E, 0x200F, 0x202A...0x202E, 0x2066...0x2069: true // bidi spoofing
        case 0xFDD0...0xFDEF: true
        case let v where v & 0xFFFE == 0xFFFE: true // noncharacters
        default: "\\:*?\"<>|".unicodeScalars.contains(scalar)
        }
    }

    private static func isReserved(_ component: String) -> Bool {
        var stem = Array(component.unicodeScalars.prefix { $0 != "." })
        while stem.last == " " { stem.removeLast() }
        var view = String.UnicodeScalarView()
        view.append(contentsOf: stem)
        let name = String(view).uppercased()
        if ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"].contains(name) { return true }
        let scalars = Array(name.unicodeScalars)
        guard scalars.count == 4, name.hasPrefix("COM") || name.hasPrefix("LPT") else { return false }
        return "0123456789\u{B9}\u{B2}\u{B3}".unicodeScalars.contains(scalars[3])
    }

    private static func unsafe(_ message: String) -> FilerError { FilerError(.unsafePath, message) }
}
