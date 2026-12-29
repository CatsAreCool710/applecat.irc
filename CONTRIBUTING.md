# Working on AppleCat.Irc

## Setting up

You need the .NET 11 SDK. After cloning, run this once (on Windows, in Git Bash):

```sh
scripts/setup-dev.sh
```

It turns on the hooks and switches to `dev`. The hooks also use [gitleaks](https://github.com/gitleaks/gitleaks), [shellcheck](https://www.shellcheck.net) and [actionlint](https://github.com/rhysd/actionlint) when they are installed.

To keep builds from taking the whole processor, `git config applecat.jobs 4` lets the scripts use four at a time.

## Branches

- **`dev`** is where work happens. Larger changes get a branch from it, named for the change, such as `feat/metadata`.
- **`main`** is stable. It only takes merges from `dev`, and only when `scripts/check.sh` passes.

## Commits

One change per commit, with its tests. The first line is a plain sentence of 72 characters at most that says what changes for someone, such as `Ask for messages around a point` or `Keep the nick after a bouncer reconnects`. Then comes an empty line, and why it was changed and how it was tried.

A change that programs using the library would notice also gets a line in `CHANGELOG.md`, in the same commit: at the top of its heading, so that the newest comes first. The headings are Added, Changed, Removed, Fixed and Security, in this order. Fixed is only for what was wrong in a build that people could have.

## Checks

- **Before a commit:** not on `main`, no secrets, private files or build output, C# formatted, and a good message.
- **Before a push:** `scripts/check.sh`, which also builds without warnings and runs every test. `main` and `dev` can't be rewritten or deleted.
- **On GitHub:** the same on Windows, Linux and macOS.

## Rules for the code

- No interface code, no Windows-only code, and no packages in the library itself.
- `Session` does no I/O and has no threads. Time comes from the clock it is given.
- Nothing a server sends may throw out of the session or end the connection.
- Replayed history is only shown. It never changes state, alerts or answers.
- Passwords never reach a log or an event.
- Every fix comes with a test that fails without it. Tests use the pretend server and clock, never a public network.
- No code from other IRC programs. Specifications and observed behavior are fine.
- Names in examples and tests are reserved ones, such as `irc.example.org`. No real people, servers or passwords.

## Releases

1. On `dev`, set `Version` in `Directory.Build.props` and date the section in `CHANGELOG.md`, in one commit: `Release X.Y.Z`.
2. Merge it: `git switch main && git merge --no-ff dev`.
3. Tag it: `git tag -a vX.Y.Z -m "X.Y.Z"`.
4. Bring `dev` along: `git switch dev && git merge main`.

Versions follow [Semantic Versioning](https://semver.org). Before 1.0, a breaking change raises the second number.

## License

Every source file starts with the notice of the GNU General Public License, version 3 or later. `scripts/headers.sh --add` writes it into new files, and the commit hook checks for it. What you contribute is under the same license.
