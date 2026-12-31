# Release notes

What changed in each version, for the people who use it.

- [v0.2.0](v0.2.0.md)
- [v0.1.0](https://github.com/ObaidulKabir/AgentOS/releases/tag/v0.1.0), the first release

## Writing the notes for a version

Add `vX.Y.Z.md` here before the version is tagged. The [Release workflow](../../.github/workflows/release.yml) puts it at the top of the GitHub release, without its first line, and adds the downloads and how to verify them. A tag without its file stops the workflow before anything is built. A pre-release such as `v0.2.0-rc.1` uses the file of `v0.2.0`.

- Say what users can do now, what is not finished, and what to do before an upgrade.
- Name every database migration (ADR-0054).
- List each change that can stop an application in the [upgrade guide](../operations/upgrade-and-rollback.md#changes-that-can-stop-an-application).
- Write links as full addresses that name the version's tag. Relative links do not work on the release page.
