# Papyra

Language server for RimWorld Def XML files.

## Features (0.4.2)

- IntelliSense completion for vanilla and current-mod `*Def` tags, fields (with inherited value previews), enums, XML attributes (`ParentName`, `Name`, `Abstract`, `Class`, `Inherit`, `IsNull`, `MayRequire`), `ParentName="..."` base Defs, polymorphic `Class="..."` subclasses, and type-scoped `defName` references.
- Hover documentation showing C# field types, declaring types, default values, inherited values, full `ParentName` inheritance chains, and referenced Def metadata.
- Go to Definition (`Cmd+Click` / `F12`) on `ParentName="..."` and `DefRef` values, plus Find All References (`Shift+F12` / `Cmd+Click`) on Mod-registered `Name="..."` and `<defName>`.
- Diagnostics for unknown tags, duplicate fields, circular inheritance, invalid scalar/enum values, and redundant default or inherited values (`PAP020` / `PAP021`, configurable severity).
- Quick Fixes (`Cmd+.` / `Ctrl+.`) to cleanly remove redundant default/inherited fields individually or across a file.
- Automatic hot-reload when current-mod DLLs or Def XML files change, plus binary caching of vanilla/DLC XML indices keyed by `Version.txt`.

## Requirements

- .NET 10 runtime (`dotnet`) available on the machine.
- RimWorld installation (auto-detected on default Steam paths, or set via `papyra.rimworldPath`).
