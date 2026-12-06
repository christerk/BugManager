#!/bin/sh
# Type-check the app's C# — including the WinUI-only files — on Linux.
#
# WinUI cannot be *built* outside Windows: the markup compiler in the Windows App SDK
# package is a net472 executable (XamlCompiler.exe), and its in-process alternative
# fails to load its own types here. Both are only needed to turn XAML into the partial
# class holding each x:Name field and InitializeComponent(), so this script emits a
# stand-in for that one file (xamlstub.py), switches the XAML compile off, and lets the
# real C# compiler run over the real Windows App SDK reference assemblies.
#
# That catches missing usings, a member declared twice in one type, an API that isn't in
# the pinned Windows SDK projection, wrong overloads and wrong argument names — the
# errors a syntax-only sweep cannot see. It does not check the XAML: keep `dotnet build`
# on Windows for that, and README's other Linux checks for the markup's own consistency.
#
# Needs a .NET 10 SDK and Python 3, and network access for the first restore.
#
#   ./tools/uicheck/uicheck.sh              # quiet: errors and a verdict
#   VERBOSE=1 ./tools/uicheck/uicheck.sh    # everything the compiler said
#   DOTNET=/path/to/dotnet ./tools/uicheck/uicheck.sh

set -eu

here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
project=$(CDPATH= cd -- "$here/../.." && pwd)
dotnet=${DOTNET:-dotnet}
python=${PYTHON:-python3}
work=${UICHECK_DIR:-${TMPDIR:-/tmp}/bugmanager-uicheck}

echo "project: $project"
echo "work:    $work"

rm -rf "$work"
mkdir -p "$work"

# A copy, so nothing here touches the project's own obj/ and bin/ — mixing Linux build
# output into a Windows build tree is how you get a build that fails for no visible reason.
(cd "$project" && tar --exclude=obj --exclude=bin --exclude=.vs --exclude=tools -cf - .) |
    (cd "$work" && tar -xf -)

$python -I "$here/xamlstub.py" "$work"/*.xaml "$work"/Views/*.xaml

# -t:Compile stops after CoreCompile: the self-contained and MSIX packaging steps that
# follow it need Windows-only tools and add nothing to a type check.
set -- \
    -t:Compile \
    -p:EnableWindowsTargeting=true \
    -p:EnableDefaultPageItems=false \
    -p:EnableDefaultApplicationDefinition=false \
    -p:WindowsAppSDKSelfContained=false \
    -p:EnableMsixTooling=false \
    -p:OutputType=Library

if [ "${VERBOSE:-0}" = "1" ]; then
    "$dotnet" build "$work/BugManager.csproj" "$@"
    exit $?
fi

log="$work/build.log"
# MSBuild repeats each diagnostic in its summary, and prefixes it with the work path;
# neither helps, so collapse to one readable line per distinct message.
tidy() {
    grep -E "$1" "$log" | sed -e 's/ \[[^]]*\] \*$//' -e "s|$work/||g" | sort -u
}

if "$dotnet" build "$work/BugManager.csproj" "$@" >"$log" 2>&1; then
    tidy warning | grep -v MVVMTK0045 | sed 's/^/  warn  /' || true
    echo "  ok      every .cs file compiles against the Windows App SDK 1.7 references"
    echo "          (MVVMTK0045 advisories suppressed; VERBOSE=1 to see everything)"
else
    tidy error | sed 's/^/  ERROR  /' || tail -20 "$log"
    echo "  FAILED  full output: $log"
    exit 1
fi
