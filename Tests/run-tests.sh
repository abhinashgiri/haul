#!/bin/sh
# Runs the Swift unit tests (Tests/HaulCoreTests, Swift Testing). With full Xcode plain `swift test` works; with
# only the Command Line Tools SwiftPM doesn't find Testing.framework on its own, so point it there.
# The linker's "built for newer version 14.0" warning is expected: Testing needs macOS 14, the package targets 13.
cd "$(dirname "$0")/.." || exit 1
DEV=/Library/Developer/CommandLineTools/Library/Developer
if [ -d "$DEV/Frameworks/Testing.framework" ] && [ "$(xcode-select -p 2>/dev/null)" = /Library/Developer/CommandLineTools ]; then
    exec swift test -Xswiftc -F -Xswiftc "$DEV/Frameworks" \
        -Xlinker -rpath -Xlinker "$DEV/Frameworks" -Xlinker -rpath -Xlinker "$DEV/usr/lib" "$@"
fi
exec swift test "$@"
