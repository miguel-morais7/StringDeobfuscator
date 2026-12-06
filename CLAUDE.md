# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

StringDeobfuscator is a .NET 10 WPF tool that removes string obfuscation from .NET assemblies. It uses **dnlib** (v4.5.0) for IL inspection/manipulation and **System.Reflection** to invoke the obfuscator's own decryption at runtime. The obfuscator generates a random prefix per DLL per compilation (`fex#`, `prs#`, `us#`, …), so detection is purely structural (not name-based).

## Build & Run

```bash
dotnet build
dotnet run                                                    # GUI
dotnet run -- <dll-or-dir> [<dll-or-dir> ...] [--out <dir>]   # headless CLI
```

Headless mode lives in `App.xaml.cs` (`OnStartup`): with no arguments it shows the GUI; with arguments it deobfuscates each file/directory and exits (exit code 0 ok, 1 any file failed, 2 path not found). Output defaults to `<app-dir>/deobfuscated/`.

## Architecture

The core logic lives in `Deobfuscator.cs` with a WPF GUI in `MainWindow.xaml.cs`. The deobfuscation has 6 sequential steps:

1. **Discover accessor** — Scan all types for `static string(int)` methods, then score each by counting `ldc.i4 + call` pattern hits across the assembly's IL. The candidate with the most constant-argument call sites (minimum 2) is selected as the obfuscator's decryption accessor.
2. **Collect offsets** — Walk all IL to find `ldc.i4 N; call accessor` patterns and gather unique integer keys.
3. **Resolve strings** — Load the assembly via `Assembly.LoadFrom`, invoke the real accessor via reflection for each key to get plaintext strings.
4. **Patch IL** — Replace each `ldc.i4 + call` pair with `nop + ldstr "plaintext"`.
5. **Remove encrypted resource** — Strip embedded resources that don't have the standard .NET resource magic bytes (`CECEEFBE`).
6. **Save** — Write the patched module via dnlib.

Key helper: `GetLdcI4Value` extracts the integer operand from all `ldc.i4` variants (including shorthand opcodes like `ldc.i4.0` through `ldc.i4.8` and `ldc.i4.m1`).

## Key Design Decisions

- The tool uses **two separate dnlib module loads**: one read-only scan pass to identify the accessor, then a second mutable pass for patching. This avoids state issues.
- Obfuscator types are intentionally **not removed** from the output assembly — only the encrypted resource is stripped. Removing types requires full reference analysis and is error-prone.
- String resolution uses **runtime reflection** (loading the target DLL into the tool's process). The tool must target a .NET version **≥ the target's** (Service Studio 11.55.94+ assemblies are .NET 10) and probes the target's own folder for dependencies via a temporary `AssemblyResolve` handler.
- The accessor is resolved by **method name + signature across all loaded types**, not by declaring-type name: obfuscated type names can contain characters that don't round-trip between dnlib and reflection.
