# Papyra

Language server for RimWorld Def XML files.

## Features (0.3.0)

- IntelliSense completion for vanilla and current-mod `*Def` tags, fields (with inherited value previews), enums, XML attributes (`ParentName`, `Name`, `Abstract`, `Class`, `Inherit`, `IsNull`, `MayRequire`), `ParentName="..."` base Defs, and polymorphic `Class="..."` subclasses.
- Hover documentation showing C# field types, declaring types, default values, inherited values, and full `ParentName` inheritance chains.
- Go to Definition (`Cmd+Click` / `F12`) on `ParentName="..."` and Find All References (`Shift+F12` / `Cmd+Click` on Mod `Name="..."`).
- Diagnostics for unknown tags, duplicate fields, circular inheritance, invalid scalar/enum values, and redundant default or inherited values (`PAP020` / `PAP021`, configurable severity).
- Quick Fixes (`Cmd+.` / `Ctrl+.`) to cleanly remove redundant default/inherited fields individually or across a file.

## Requirements

- .NET 10 runtime (`dotnet`) available on the machine.
- RimWorld installation (auto-detected on default Steam paths, or set via `papyra.rimworldPath`).
