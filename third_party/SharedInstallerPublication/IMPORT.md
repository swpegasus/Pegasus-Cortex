# Shared installer publication source snapshot

The `v1` directory is an exact snapshot of Cerebral's
`tools/SharedInstallerPublication/v1`, version `1.0.0-source`. The upstream
license and provenance are included unchanged. Cortex must use this local
snapshot rather than a sibling checkout.

SHA-256 values:

- `v1/source-manifest.v1.json`: `4b858c01379b9ac18639f6d961225d864fc4a3fbf6b2e05e1b960b6b9a80b18e`
- `v1/PROVENANCE.md`: `1c8285a56bd6040804edaae2af0742226d205889e5104dbf36632886aed1718f`
- `v1/LICENSE`: `d898c7e77d3288b6e97c6a2f47d2107d20e96b45b41ba93c7d749d37846434df`

The manifest pins the two code files. This snapshot carries out directory
publication mechanics only: Cortex must separately admit and retain the old
and new signed packages before invoking it. Import does not authorize or prove
any actual publication.
