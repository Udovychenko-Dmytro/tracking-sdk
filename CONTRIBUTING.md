# Contributing

Thanks for your interest in the **Dmytro Udovychenko Tracking SDK**. See the root
[README.md](README.md) for the project overview (what the SDK does, its architecture, and the
implicit-requirements scorecard) before diving in here.

## Local setup

1. Install **Unity** at the version pinned in
   [`tracking-sdk/ProjectSettings/ProjectVersion.txt`](tracking-sdk/ProjectSettings/ProjectVersion.txt)
   (the `m_EditorVersion` line) — don't assume a specific version number, it can change over time.
2. Clone the repo and open the `tracking-sdk/` subfolder as the Unity project (that folder, not the
   repo root, is what Unity Hub should open — see "Repository layout" in the root README).
3. SDK source lives under
   `tracking-sdk/Packages/com.dmytroudovychenko.tracking/Runtime`; tests under `…/Tests/Editor`;
   the runnable demo under `tracking-sdk/Assets/TrackingDemo`.

## Running the test suite

The project has no separate CLI build step — the **headless Unity EditMode test run** is both the
compile check and the test suite. Full instructions, the canonical script, current suite size, and
how to read a failure live in
[KnowledgeBase/Documentation/TESTING.md](KnowledgeBase/Documentation/TESTING.md).

Quick summary: close the Unity Editor first (the project is single-instance-locked), then run

```bash
"<path-to-Unity>/Unity" -runTests -batchmode -nographics \
  -projectPath tracking-sdk \
  -testPlatform EditMode \
  -testResults results.xml -logFile test.log
```

or, inside the Editor, **Window → General → Test Runner → EditMode → Run All**.

Run this after any change that touches `.cs` / `.asmdef` / `.asmref` files. Docs-only, YAML-only,
or `Documentation~/track.php`-only changes don't need it.

## Coding standards

All C# contributions follow the SDK's established conventions: `m_camelCase` private fields,
`UPPER_SNAKE_CASE` constants, explicit enum indices, `DmytroUdovychenko.Tracking` namespaces,
`sealed` concrete classes, dependency injection via optional constructor seams, error isolation
(the public API never throws into caller code), and `ConfigureAwait(false)` on library awaits.
Match the style of the surrounding code — read a few existing `Runtime/` files before opening a PR
that touches source.

## Branches and pull requests

- Branch off `main`; don't commit directly to it.
- Keep PRs focused on one feature or fix each — smaller PRs are easier to review.
- Use the PR template ([`.github/pull_request_template.md`](.github/pull_request_template.md)); it
  will pre-fill when you open a PR on GitHub.

## CHANGELOG discipline

This project keeps a [Keep a Changelog](https://keepachangelog.com/en/1.1.0/)-style
`CHANGELOG.md` at
[`tracking-sdk/Packages/com.dmytroudovychenko.tracking/CHANGELOG.md`](tracking-sdk/Packages/com.dmytroudovychenko.tracking/CHANGELOG.md).
Every user-facing change (new API, behavior change, fix, removal) should land under the
`## [Unreleased]` section **as part of your PR** — don't defer it to release time.

## Versioning and releases

**Version bumps and releases are maintainer-only actions.** Please don't bump `version` in
`package.json`, `TrackingSdk.VERSION`, or the pinned version assertion in the test suite as part of
a contribution PR — the maintainer handles releases (which also renames the `[Unreleased]`
CHANGELOG section to a dated version section) separately from feature/fix work.

## Keeping LICENSE files in sync

This repository intentionally carries **two** copies of the MIT license text: the root
[`LICENSE`](LICENSE) (for GitHub's license detection) and the package's
[`tracking-sdk/Packages/com.dmytroudovychenko.tracking/LICENSE.md`](tracking-sdk/Packages/com.dmytroudovychenko.tracking/LICENSE.md)
(shipped inside the UPM package). If you ever need to change the license, update **both** files
identically in the same PR.

## Code of conduct

Participation in this project is governed by the
[Contributor Covenant](CODE_OF_CONDUCT.md).
