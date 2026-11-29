# Contributing to Lantern

Thanks for wanting to help. Here is how ideas and changes flow.

## Asking for an improvement

Open an issue with the **Improvement request** form. Describe the situation behind the request, not just the feature: "I can't tell which waiting chat asked first" is more useful than "add sorting". Requests are labelled `enhancement` and discussed in the issue comments before work starts, so nobody builds something that won't be merged.

Found a bug? Use the **Bug report** form and include `hook-errors.log` if you have one.

## Making a change

1. Fork the repo and create a branch from `main` (for example `feat/sort-waiting-chats`).
2. Make your change. The app lives in [`src/Lantern.cs`](src/Lantern.cs) and must stay C# 5 (no string interpolation, `?.` or expression-bodied members), because it compiles with the compiler built into Windows.
3. Build and test:

   ```powershell
   ./build.ps1
   ./tests/run-tests.ps1
   ```

4. Add a test in [`tests/run-tests.ps1`](tests/run-tests.ps1) for any change to hook handling, statuses, titles or output parsing.
5. For visual changes, run `./docs/make-screenshot.ps1` and attach the image to your PR.
6. Open a pull request and fill in the template.

## What happens on a pull request

- **CI** builds Lantern and runs the tests on a Windows runner.
- **The CI bot comments** on the PR with the build and test results, any failing tests, and a link to download the built `Lantern.exe`, so reviewers can try your change without building it. The comment updates in place on every push.
- **Review** happens in PR comments. Use GitHub suggestions for small fixes. Push follow-up commits to the same branch; don't force-push once review has started.
- A maintainer merges when CI is green and review comments are resolved.

PRs from forks run CI with a read-only token, so the bot may not be able to comment. The results are still on the PR's **Checks** tab.

## Releases

Maintainers tag `vX.Y.Z` on `main`. The release workflow builds, tests and publishes `Lantern-vX.Y.Z.zip` with the exe and install scripts.

## Code of conduct

Be kind and assume good intent. Critique code, not people.
