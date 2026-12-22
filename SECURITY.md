# Security Policy

## Supported Versions

| Version | Supported |
| :--- | :--- |
| `1.0.x` | Yes |
| `< 1.0.0` (legacy WPF) | No |

## Reporting a Vulnerability

If you discover a security vulnerability in Manikin (for example, in `.vpk` / `.manikin.zip` archive extraction, path traversal handling, Unity IPC / batch invocation, or auto-updater verification), please **do not** open a public GitHub Issue.

Instead, report it privately via **GitHub Security Advisories** ("Report a vulnerability" under the repository's **Security** tab):

- https://github.com/rinchan-hoshino/manikin/security/advisories/new

Please include:
- A clear description of the vulnerability and potential impact
- Steps to reproduce or a minimal proof of concept
- Affected Manikin version and operating system

We will acknowledge receipt and work on a fix and coordinated disclosure as promptly as possible.

## Scope Notes

- **Unity Projects & C# Scripts**: Opening a Unity project invokes the Unity Editor on that project. Only open Unity projects and `.manikin.zip` bundles from sources you trust.
- **Auto-Updater Integrity**: Release downloads are verified against SHA-256 checksums and exact byte lengths before replacing binaries.
- **Third-Party Binaries**: `tools/nekomdl.exe` is an external third-party compiler binary; see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
