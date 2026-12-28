# Build, packaging and release

## Support policy

Explicitly declare minimum Windows, Linux distribution/desktop, iOS version and CPU architectures. Do not imply all Linux distributions are supported because a binary launches on one system.

## Windows

Produce signed MSIX or installer with stable identity and publisher. Define update/rollback strategy. Start listener only on user action or a clearly explained setting. Scope firewall exceptions narrowly to the app/private network where possible. Test standard-user install, upgrade, uninstall and data cleanup.

## Linux

Choose GTK/libadwaita or documented alternative in an ADR. Choose runtime/dependency strategy. Start with one package format and explicit distro support. Do not silently require root. Provide firewall guidance without disabling firewall globally. Test on clean VMs.

## iOS

Use unique bundle ID and managed signing. Add local-network usage description and Bonjour service declarations. Declare only necessary capabilities/entitlements. Validate privacy disclosures and applicable privacy manifest requirements for dependencies/APIs. Test TestFlight install, upgrade, denied permissions and app lifecycle. Do not imply unrestricted background execution.

## CI

Desktop build/test on Windows and Linux agents; Swift build/test on macOS; protocol fixture compatibility; static analysis and dependency scanning; package smoke tests. Release signing only from protected release workflows/environments.

## Versioning

Semantic versioning for apps; independent wire protocol version. Optional fields remain backward-compatible. Breaking protocol changes require negotiation and compatibility tests.

## Release checklist

- [ ] Version/changelog.
- [ ] Supported OS matrix tested.
- [ ] All P0 requirements pass.
- [ ] No critical/high security issues.
- [ ] Signed artifacts and checksums.
- [ ] Privacy policy/support details.
- [ ] Store metadata/screenshots.
- [ ] Known limitations including wired status documented.
- [ ] Upgrade/uninstall tested.
