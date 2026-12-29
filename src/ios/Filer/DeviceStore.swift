import CryptoKit
import FilerProtocol
import Foundation
import Security

/// The computer this phone was last connected to.
struct SavedComputer: Codable, Equatable {
    var name: String
    var fingerprint: Data
    var hosts: [String]
    var port: UInt16
}

/// This phone's identity key and the known computer. Both stay on this device and out of backups.
enum DeviceStore {
    static func key() -> P256.Signing.PrivateKey {
        if let data = read("device-key"), let key = try? P256.Signing.PrivateKey(rawRepresentation: data) { return key }
        let key = P256.Signing.PrivateKey()
        write(key.rawRepresentation, "device-key")
        return key
    }

    static var computer: SavedComputer? {
        get { read("computer").flatMap { try? JSONDecoder().decode(SavedComputer.self, from: $0) } }
        set { write(newValue.flatMap { try? JSONEncoder().encode($0) }, "computer") }
    }

    private static func query(_ account: String) -> [CFString: Any] {
        [kSecClass: kSecClassGenericPassword, kSecAttrService: "filer", kSecAttrAccount: account]
    }

    private static func read(_ account: String) -> Data? {
        var result: CFTypeRef?
        let request = query(account).merging([kSecReturnData: true]) { $1 }
        return SecItemCopyMatching(request as CFDictionary, &result) == errSecSuccess ? result as? Data : nil
    }

    private static func write(_ data: Data?, _ account: String) {
        SecItemDelete(query(account) as CFDictionary)
        guard let data else { return }
        let item = query(account).merging([
            kSecValueData: data, kSecAttrAccessible: kSecAttrAccessibleWhenUnlockedThisDeviceOnly,
        ]) { $1 }
        SecItemAdd(item as CFDictionary, nil)
    }
}

enum Hotspot {
    /// Personal Hotspot always gives this phone 172.20.10.1, and its guests one of the next 13 addresses.
    static var isOn: Bool {
        var list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0 else { return false }
        defer { freeifaddrs(list) }
        return sequence(first: list, next: { $0?.pointee.ifa_next }).contains { item in
            guard let address = item?.pointee.ifa_addr, address.pointee.sa_family == sa_family_t(AF_INET) else { return false }
            let value = address.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
            return UInt32(bigEndian: value) == 0xAC14_0A01
        }
    }

    static var guests: [String] { (2...14).map { "172.20.10.\($0)" } }
}
