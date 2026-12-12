# Publishing Koto packages to nuget.org (maintainers)

Repo: github.com/arigatory/Koto — the canonical source; work from a clone of it.

## Release flow

1. Per-package READMEs are current: each package ships its own, and nuget.org shows it for that version forever.
2. A public API change: the guide `docs/migrations/<from>-to-<to>.md` (English, before/after code), `PLAN.md` (Russian),
   `PackageReleaseNotes` in `src/Directory.Build.props`, «Upgrading from …» in affected READMEs, `skills/koto/`
   (`koto-version` in its frontmatter).
3. Bump `<Version>` in `src/Directory.Build.props`; test fully and `dotnet pack` in Release (a published version can only
   be unlisted). Push `main` and wait for a green CI on `main`; only then tag `vX.Y.Z` and push the tag.
4. `publish.yml` runs on the tag: build, test, pack with the version of the tag, push all packages with nuget.org
   **Trusted Publishing** (OIDC; a policy for `arigatory/Koto` + `publish.yml`, glob `Koto.*`; no API key). A 403 means
   the policy is missing: https://www.nuget.org/account/apikeys.
5. `gh run watch`, then check the version on nuget.org.

## Rules

Consumers use `<PackageReference>`, never a `ProjectReference` across repos, and follow the guide when they bump.
Changes to Koto are universal (no consumer logic); new dependencies are MIT/Apache 2.0.
