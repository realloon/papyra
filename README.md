# Papyra

Language server for RimWorld XML files.

## Features

### Completion

Vanilla and mod types, fields, enums, attributes, `ParentName`, polymorphic `Class`, and `defName` references.

### Hover

C# field types, default and inherited values, inheritance chains, and referenced Def metadata.

### Navigation

Go to Definition for `ParentName` and Def references; Find All References for mod `Name` and `defName`.

### Diagnostics & Quick Fixes

Unknown tags, duplicate fields, invalid values, circular inheritance, and one-click removal of redundant default or inherited fields.

### Hot Reload

Automatically reloads when your mod's assemblies or XML files change.

## Requirements

- [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- RimWorld installation (auto-detected, or set `papyra.rimworldPath`)
