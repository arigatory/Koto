# Spec-driven development workflow (Koto style)

The process used to build Koto itself; apply it to new packages, services, and non-trivial features.

```
spec → plan → ADR(s) → implement (test-first) → verify → docs + skill → release
```

1. **Spec first** (`docs/packages/NN-<name>.md`): goals and non-goals, the public API with a usage snippet,
   dependencies and their licenses, open questions.
2. **Decisions as ADRs** (`adr/ADR-NNN-<slug>.md`: status, context, options, decision, consequences). Revise, do not
   rewrite silently.
3. **`PLAN.md`**: phases with status and the changes of each release (Russian); migration guides in `docs/migrations/`.
4. **Test-first**, a test project per package (`tests/<Package>.Tests`), with `Koto.Testing`; `Concurrently` for
   invariants under load, Testcontainers for Postgres/Kafka, `[Trait("Category", "Integration")]` on tests that need
   Docker (`scripts/test-fast.sh` while working, `scripts/test-all.sh` before a commit). A rule someone could get wrong
   is better a mechanism (analyzer, start-up check, one-line test) than a sentence. A change to the happy path goes into
   `samples/` first: snippets are copied by `python3 scripts/sync-snippets.py`. Warnings are errors;
   `ConfigureAwait(false)` in libraries.
5. **Done** when ADRs, tests, samples, package READMEs, `skills/koto/` and the migration guide agree with the code.
6. **Release**: [publishing.md](publishing.md).
