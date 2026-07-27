# HBA Workshop

Avalonia desktop GUI (Hba.Workbench, published as `helbreath_archive_workbench`) for
browsing, editing, and authoring `.hba` archives: a VSCode-style asset workbench with a
sprite/frame editor (with a non-blocking animation preview), JSON editor, and audio preview.

It builds on the `Hba.Core` C# library, which lives in the separate **hba-lib**
repository and is consumed here as a git submodule.

## Cross-repo dependency (important)

`Workshop.sln` will NOT build from a plain clone: `src/Hba.Workbench/Hba.Workbench.csproj`
has a `ProjectReference` to `external/hba-lib/projects/hbatool/Hba.Core/Hba.Core.csproj`,
which only exists once the **hba-lib** git submodule is initialized. This cross-repo
dependency is expected.

    git clone --recursive <this-repo>            # clones hba-workshop + hba-lib submodule

or, if you already cloned without `--recursive`:

    git submodule update --init                  # pulls hba-lib into external/hba-lib

**Submodule URL:** `.gitmodules` currently points at a local path
(`C:/Users/ShadowEvil/source/repos4/hba-lib`) so it works on this machine before hba-lib
has a remote. Once hba-lib is pushed to its private host, repoint it:

    git submodule set-url external/hba-lib <private-hba-lib-url>
    git commit -am "point hba-lib submodule at remote"

**Local-path caveat:** while the submodule URL is a local path, git blocks the transport by
default (a security default since git 2.38). Clone/update with the flag enabled:

    git -c protocol.file.allow=always clone --recursive <this-repo>
    git -c protocol.file.allow=always submodule update --init

This caveat disappears once the URL is a normal https/ssh remote.

## Build

Prerequisite: the .NET 8 SDK.

    git submodule update --init
    dotnet build Workshop.sln

## Publish (portable win-x64, framework-dependent)

    dotnet publish src/Hba.Workbench/Hba.Workbench.csproj /p:PublishProfile=win-x64

Output lands in `src/Hba.Workbench/bin/publish/` - one small exe plus a few native
sidecar DLLs (Skia / HarfBuzz / ANGLE). Requires the .NET 8 runtime on the target
machine (the publish profile is framework-dependent, not self-contained).

## Layout

    Workshop.sln
    src/Hba.Workbench/          the Avalonia GUI
    external/hba-lib/           git submodule -> the hba-lib repo (provides Hba.Core)
