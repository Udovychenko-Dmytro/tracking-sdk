## What changed and why

<!-- One-line (or short) description of the change and the motivation behind it. -->

## Checklist

- [ ] Tests added/updated for this change (the project's compile check is the headless Unity
      EditMode test run — see [`KnowledgeBase/Documentation/TESTING.md`](../KnowledgeBase/Documentation/TESTING.md)).
- [ ] `CHANGELOG.md`'s `[Unreleased]` section is updated
      ([`tracking-sdk/Packages/com.dmytroudovychenko.tracking/CHANGELOG.md`](../tracking-sdk/Packages/com.dmytroudovychenko.tracking/CHANGELOG.md))
      for any user-facing change (new API, behavior change, fix, removal).
- [ ] Docs are synced with the code — if this PR changes a file or symbol that's referenced in the
      root `README.md`, the package `README.md`, `Documentation~/`, or `KnowledgeBase/`, those
      references (including any test counts) have been updated to match in the same PR.
- [ ] **No version bump included.** Bumping `package.json`'s `version`, `TrackingSdk.VERSION`, or
      the pinned version test is a maintainer-only action taken at release time — please don't
      include it in a feature/fix PR.

## Related issues

<!-- Link any related issues, e.g. "Closes #123". -->
