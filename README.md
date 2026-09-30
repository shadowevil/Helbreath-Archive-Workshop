# HBA Workshop

Avalonia desktop GUI (Hba.Workbench, published as `helbreath_archive_workbench`) for
browsing, editing, and authoring `.hba` archives: a VSCode-style asset workbench with a
sprite/frame editor (with a non-blocking animation preview), JSON editor, and audio preview.

It builds on the `Hba.Core` C# library, which lives in the separate **hba-lib**
repository and is reached here through a local directory junction.

## Cross-repo dependency (important)

`Workshop.sln` will NOT build from a plain clone: `src/Hba.Workbench/Hba.Workbench.csproj`
has a `ProjectReference` to `external/hba-lib/projects/hbatool/Hba.Core/Hba.Core.csproj`.
`external/` is gitignored; each machine points `external/hba-lib` at its own hba-lib
checkout with a junction (no admin rights needed). With hba-lib cloned as a sibling:

    New-Item -ItemType Junction -Path external\hba-lib -Target ..\hba-lib   # PowerShell, from the repo root

If hba-lib moves, delete the junction (not its target) and recreate it.

## Build

Prerequisite: the .NET 8 SDK.

    dotnet build Workshop.sln          # after creating the junction above

## Publish (portable win-x64, framework-dependent)

    dotnet publish src/Hba.Workbench/Hba.Workbench.csproj /p:PublishProfile=win-x64

Output lands in `src/Hba.Workbench/bin/publish/` - one small exe plus a few native
sidecar DLLs (Skia / HarfBuzz / ANGLE). Requires the .NET 8 runtime on the target
machine (the publish profile is framework-dependent, not self-contained).

## Layout

    Workshop.sln
    src/Hba.Workbench/          the Avalonia GUI
    external/hba-lib/           local junction -> the hba-lib repo (provides Hba.Core)
