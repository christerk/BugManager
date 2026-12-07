# BugManager

A Windows desktop app for working through the [FUMBBL](https://fumbbl.com) bug
tracker. Open reports are shown as cards on a board, and clicking one slides the
full report in from the right. Signed in, you can triage from the app: change status
and tags, comment, attach pictures and mark duplicates.

Built with .NET 10 and WinUI 3, unpackaged.

## Install

Download the installer from the [Releases](../../releases) page: the `.msi` or the
`-setup.exe`, whichever you prefer; they install the same thing. It needs 64-bit
Windows 10 1809 or later and brings everything it needs with it, .NET included.
It installs to Program Files with a Start menu entry, and uninstalls from Settings ›
Apps. Your settings stay in `%LOCALAPPDATA%\BugManager`.

## Build and run

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and
Windows 10 1809 or later.

```powershell
dotnet build
dotnet run
```

Or open the project in Visual Studio and press F5. The built `.exe` needs the .NET 10
Desktop Runtime; the Windows App SDK runtime ships with it.

## Using it

**The board.** *Group by* picks what the columns are: a tag category (Skill,
Severity…) or Status. Reports with no tag in the category go to *Ungrouped*. A report
with two tags from the category shows in both columns. Drag a column header to
reorder the columns; the order is remembered per grouping.

**Filtering.**
- The app buttons (FFB, FFBStats, Website, Uncategorized) narrow the board to one app.
- The filter icon on a column header keeps only that column's reports, even after
  you regroup.
- The search box matches report numbers, titles, report text and the names of people
  who posted, and it tolerates small typos.
- Active filters show as pills you can remove.

**Saved views.** The *Views* button at the start of the filter row saves the
filters in force under a name: Group by, the app button, column filters, the search
and the Duplicates toggle. Pick a view from the same menu to switch to it. The button
shows the name of the view the board matches, and goes back to *Views* when you
change a filter. Saving under an existing name replaces that view.

**Reading a report.** Click a card. The pane shows the report's fields, linked
reports, the text and the thread, with BBCode rendered and pictures you can click
to enlarge. Links to other bug reports open in the pane, and *Back* returns. Close
the pane with Esc, its close button, or a click on an empty part of the board.

**Signing in.** Settings › Account takes an OAuth client id and secret from your
FUMBBL account. They're stored in Windows Credential Manager, never in plain text.
Signed out, the app still reads everything.

**Changing reports** (signed in):
- **Status and tags:** click a field in the pane, or drag a card to another column.
- **Comments:** written at the bottom of the pane, in BBCode, with a preview.
  Ctrl+Enter posts. Ctrl+V pastes a picture to attach. Each report keeps its own
  unsent draft while the app runs.

Changes show once FUMBBL accepts them; a refusal says why.

**Duplicates.** Mark a report as a duplicate of another in any of three ways:
- Drag its card onto the original and release with Ctrl held.
- Use the copy icon in its pane.
- Right-click a linked-report pill.

The app posts a "Duplicate of #N" comment on the duplicate; FUMBBL has no duplicate
status. Duplicates then leave the board and are listed, readable, under their
original, whose card shows "+N dup". When you close the original, the app offers
to close its duplicates too.

A duplicate whose original is closed comes back on the board in amber, so it isn't
left open by mistake. The *Duplicates* toggle shows all of them on the board.

**Virtual tags.** Settings › Virtual tags builds a computed category from two real
ones through a table. For example, Priority from Complexity × Severity. It works
like any category on the board but is never sent to FUMBBL.

**Translation.** Settings › Translation can point at any OpenAI-compatible server.
A 💬 link then translates a report or comment into English. The API key is kept in
Credential Manager.

**Other settings.** Text sizes for the board and the pane, and which categories
appear in Group by. These, plus the grouping, filters, column order and saved views, are saved
in `%LOCALAPPDATA%\BugManager\settings.json`.

## The FUMBBL API

The app uses `https://fumbbl.com/api/bug/`:
- **Read:** `search`, `details/{id}`, `comments/{id}` and `tags`.
- **Write:** `setstatus/{id}/{status}` and `postcomment/{id}`, plus
  `/api/image/upload` for pictures.

The write calls aren't in the published API spec; they mirror what FUMBBL's own bug
page sends.

Quirks worth knowing:
- Errors come back as HTTP 200 with a JSON string such as `"Error:2 …"`.
- Ids and scores are strings, and tags are positional arrays.
- `search` ignores its `tag` field, so all filtering happens in the app.
- `details` has no report body. The body is the first comment in the thread.

## Code layout

| Path | What's there |
|---|---|
| `MainWindow.xaml` / `.cs` | The window's frame: layout, settings load and save, Esc, the pane's slide (`MainWindow.Pane.cs`) |
| `Views/` | The window's parts: header, board (with drag and drop), report pane, image viewer, settings and confirm dialogs |
| `ViewModels/` | `MainViewModel` (split into partial files by feature) and the card, column and comment view models |
| `Services/` | API client, BBCode parser and renderer, fuzzy search, settings, credentials, translation, virtual tags, duplicate markers |
| `Models/` | API records and the JSON converters for the API's odd shapes |
| `Helpers/` | Converters, `WrapPanel`, BBCode attached properties, the Win32 key and pointer calls drag and drop needs |
| `tools/verify/` | Behaviour checks against a local fake of the API |
| `tools/uicheck/` | Compiles the WinUI C# on Linux, without the XAML compiler |
| `installer/` | WiX sources and the script that builds the release installers |

## Checks

```powershell
dotnet run --project tools/verify
```

This runs the view models and services against recorded API replies served
locally. It never contacts fumbbl.com. It prints any failures and a total, and exits
non-zero on failure. `tools/uicheck/uicheck.sh` type-checks the WinUI code on
Linux; only a Windows build checks the XAML.

## Release installers

```powershell
powershell -ExecutionPolicy Bypass -File installeruild.ps1
```

Publishes a self-contained x64 build and wraps it with [WiX Toolset 3.11](https://wixtoolset.org/docs/wix3/)
into `artifacts\BugManager-<version>-x64.msi` and `-setup.exe`. The version comes from
`<Version>` in `BugManager.csproj`.

## Known limitations

- Only open reports are loaded, and there's no paging.
- `[img]` inside comment text shows as a link. Attached pictures do show.
- `[s]` isn't rendered. Quotes and `[code]` get no indent or background.
- The pane and columns can't be resized by dragging.
- Dark theme only.

## License

[MIT](LICENSE). The license also comes with every install, as `LICENSE.txt` in the
install folder.
