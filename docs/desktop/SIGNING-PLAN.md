# Code signing preparation (pending provider acceptance)

Verba is a public Apache-2.0 project. This branch demonstrates a reproducible Windows desktop build on a standard GitHub-hosted runner. The workflow currently creates **unsigned** artifacts only. It does not publish releases or use a signing key.

Proposed signing provider: [SignPath Foundation](https://signpath.org/). Acceptance has not yet been granted. We will not claim a SignPath certificate until the application is approved.

Planned roles: the repository maintainer reviews changes and manually approves each signing request. The signing key will remain with the provider. No signing of third-party Node/.NET binaries with the Verba project certificate; use their upstream distribution signatures/licenses. Sign only Verba-owned executable/library artifacts originating from the verified GitHub build, then repackage and regenerate the checksums; acceptance/policy configuration may require additional review.

Privacy: [Desktop privacy boundaries](PRIVACY.md). Opening the application does not start capture; audio and transcription are processed locally. Speech packs download on explicit request. Exports remain separate local actions.

The GitHub workflow uses pinned actions, a pinned SDK and Node version, a read-only repository token, short artifact retention, and does not expose credentials or public release publishing permissions. It will be extended with a provider signing request and artifact verification only after approved project configuration.
