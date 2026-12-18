# Shared installer bootstrap source snapshot

The `v1` directory is an exact source snapshot of Cerebral's
`tools/SharedInstallerBootstrap/v1`, version `1.0.1-source`. It includes the
upstream license and provenance without modification. Cortex builds must use
this local snapshot, not a sibling checkout.

The SHA-256 of `v1/source-manifest.v1.json` is
`5c848617f9a68b9b71bd441d687c1e71fc24ea0ca04188839a216d2e68e37984`.
The SHA-256 of `v1/PROVENANCE.md` is
`1c5a24bca42bb8b76369f1633e40c5a50c61d8bf068ca02c46eded1f8af7cec6`;
the SHA-256 of `v1/LICENSE` is
`d898c7e77d3288b6e97c6a2f47d2107d20e96b45b41ba93c7d749d37846434df`.
The manifest records the individual code file lengths and hashes. A signing
or release pass must verify the snapshot and its provenance before use.

This source snapshot alone does not establish package authenticity, installer
security, or successful installation. Cortex's own package admission and
installer integration must provide and verify those properties.
