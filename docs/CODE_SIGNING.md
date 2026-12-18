# Code signing policy

WS Nexus distributes Windows x64 installers and ZIP files through [GitHub Releases](https://github.com/vincent12233/WS-Nexus-Desktop/releases). Versions 0.2.27 and 0.2.28 used a self-signed project certificate. They do not have a publicly trusted publisher. Do not install that certificate as a trusted root.

For future Windows releases, subject to acceptance into the Foundation program and successful verification of each signature, the signing credit will be as follows.

Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by [SignPath Foundation](https://signpath.org/)

## Responsibilities

- Committer and reviewer — [vincent12233](https://github.com/vincent12233). Changes from other contributors require review, including build scripts and workflow changes.
- Signing approver — [vincent12233](https://github.com/vincent12233). Check the source commit, build origin and requested files before manually approving each request. Multi-factor authentication is required for repository and SignPath access.
- Only builds from this repository's main branch in GitHub Actions qualify. The scope is the WS Nexus executable, Windows and Core assemblies, uninstaller and Setup executable built by this project. Preserve upstream binaries and their signatures.
- Check the Windows trust chain, timestamp, publisher, product and version before release. Compare installer contents against the ZIP. A separate workstation key authorizes the release digests. It does not establish Windows publisher trust.

See the [release procedure](RELEASE.md) and [privacy policy](PRIVACY.md). Report unexpected signatures via [GitHub Issues](https://github.com/vincent12233/WS-Nexus-Desktop/issues) with the version and SHA-256, omitting customer information and credentials.
