"""Stand in for the WinUI markup compiler, which is a Windows-only executable.

The markup compiler generates, for each XAML file, a partial class holding the
``x:Name`` fields and ``InitializeComponent()``. The app's C# compiles against those
members, so a copy of them is enough to type-check every ``.cs`` file here — which is
what this script emits, next to each XAML file it is given.

This is deliberately a *shape* match, not the real thing: nothing here validates the
XAML itself, and no BAML/.xaml output is produced. Run ``dotnet build`` on Windows for
that. What this catches is every C# symbol error: missing usings, a name used twice in
one type, an API that isn't in the pinned Windows SDK projection, a wrong overload.
"""

import os
import sys
import xml.etree.ElementTree as ET

CLASS = "{http://schemas.microsoft.com/winfx/2006/xaml}Class"
NAME = "{http://schemas.microsoft.com/winfx/2006/xaml}Name"

HEADER = """// Emitted by tools/uicheck for the Linux type-check; not part of the app.
#nullable enable
#pragma warning disable CS0169, CS0649
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using BugManager.Helpers;
using BugManager.Views;

"""

for path in sys.argv[1:]:
    tree = ET.parse(path)
    root = tree.getroot()
    qualified = root.get(CLASS)
    if not qualified:
        continue

    parts = qualified.rsplit(".", 1)
    name = parts[-1]
    namespace = parts[0] if len(parts) == 2 else ""

    named = []
    for element in tree.iter():
        if element is root:
            continue

        # x:Name inside a template names a part of it; as a field it is simply unused.
        identifier = element.get(NAME) or element.get("Name")
        if identifier:
            named.append((element.tag.split("}")[-1], identifier))

    out = os.path.join(os.path.dirname(path), name + ".uicheck.g.cs")
    with open(out, "w") as handle:
        handle.write(HEADER)
        if namespace:
            handle.write(f"namespace {namespace};\n\n")
        handle.write(f"partial class {name}\n{{\n")
        for tag, identifier in named:
            handle.write(f"    internal {tag} {identifier} = null!;\n")
        handle.write("\n    private void InitializeComponent() { }\n}\n")

    print(f"stub {os.path.basename(out)}: {len(named)} named elements")
