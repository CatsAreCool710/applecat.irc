#!/bin/sh
# Everything that must hold before a push: no secrets, sound scripts, good
# commit messages, formatting, a build without warnings, and every test.
# Tools that aren't installed are skipped with a note. CI has them all.
set -eu
cd "$(dirname "$0")/.."

has() {
    command -v "$1" >/dev/null 2>&1 && return 0
    echo "check: $1 isn't installed, so its check was skipped." >&2
    return 1
}

if has gitleaks; then gitleaks git . --no-banner --redact --log-level warn; fi
if has shellcheck; then shellcheck scripts/*.sh .githooks/*; fi
if has actionlint; then actionlint; fi
scripts/commit-lint.sh HEAD

# Leaves nothing running afterwards, and leaves the computer some room.
export MSBUILDDISABLENODEREUSE=1
quiet="-maxcpucount:4 -p:UseSharedCompilation=false -verbosity:quiet -nologo"

dotnet restore --locked-mode -verbosity:quiet
dotnet format --verify-no-changes --no-restore
# shellcheck disable=SC2086 # Several options.
dotnet build --no-restore --configuration Release $quiet
dotnet tests/AppleCat.Irc.Tests/bin/Release/net11.0/AppleCat.Irc.Tests.dll
echo "check: all good"
