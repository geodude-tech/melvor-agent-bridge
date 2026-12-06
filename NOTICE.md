# Notices

The code in this repository is under the MIT licence (`LICENSE`). This project is not
affiliated with, endorsed by or supported by Games By Malcs, Jagex, or anyone else involved
in making or publishing Melvor Idle 2.

## What is not in this repository

- **No game code.** None of the game's assemblies (`GamesByMalcs.Melvor2.dll`, `GodotSharp.dll`
  or any other file from the game folder) is in this repository or in its install payload.
  To build, you copy those two DLLs from *your own* installed game into `ref/`, which is
  git-ignored. They are used only as compile-time references.
- **No decompiled source** of the game is in this repository, and none is accepted.
- **No game data, text, names lists, icons or art.** The mod reads the running game's state
  at run time on the player's own machine and reports ids (for example `MelvorBase:OakLog`).
  Ids and names that appear in docs and tests are there only to describe what the code does.
- The game's own startup sequence is *called*, not copied: the bootstrap invokes the same
  public GodotSharp entry points that every Godot C# game's generated entry point calls.

## Other people's code in the install payload

`scripts/package.sh` builds a payload that also contains:

| What | Licence | From |
|---|---|---|
| .NET runtime (self-contained copy, same patch version the game ships) | MIT | https://github.com/dotnet/runtime |

## Prior art

The loading idea (Godot's `override.cfg` naming another assembly as the C# project, which
then starts the game's own assembly unchanged) was documented by the Windows-only Melvor Mod
Loader (https://github.com/falorfrozen-cmd/MelvorModLoader). No code from it is included here;
this is an independent implementation for the Linux build.
