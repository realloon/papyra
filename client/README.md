# Papyra

Language server for RimWorld Def XML files.

## Features (0.1.0)

- IntelliSense completion for vanilla and current-mod `*Def` tags, fields, enums, and polymorphic `Class="..."` types.
- Hover documentation showing C# field types, declaring types, and default values extracted from RimWorld and mod assemblies.
- Diagnostics for XML syntax errors, unknown tags, casing mismatches, invalid scalar/enum values, and redundant default values (`PAP020`).
- Quick Fixes (`Cmd+.` / `Ctrl+.`) to cleanly remove redundant default fields individually or across a file.

## Requirements

- .NET 10 runtime (`dotnet`) available on the machine.
- RimWorld installation (auto-detected on default Steam paths, or set via `papyra.rimworldPath`).
