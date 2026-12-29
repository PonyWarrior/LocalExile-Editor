# Official LocalExile Editor Suite

Headless editor engine, CLI, MCP servers, and Avalonia desktop suite for LocalExile assets and live client/server tooling.

## Projects

- `src/LocalExile.Editor.Core` — shared headless editor engine (VFS, transactions, undo/redo, diagnostics, semantic diff, and F1–F9 asset services).
- `src/LocalExile.Editor.Mcp` — offline MCP stdio server for workspace inspection and editing.
- `src/LocalExile.Editor.LiveMcp` — live loopback HTTP/SSE bridge and MCP server for LECE (`OverlayControlServer`) and `GameServer.Gateway` (`LiveEditorRpcServer`).
- `src/LocalExile.Editor.Cli` — command-line interface.
- `src/LocalExile.Editor.App` — Avalonia desktop editor application.
- `tests/LocalExile.Editor.Tests` — unit, hardening regression, and loopback E2E test suite.

## Build & Test

```powershell
dotnet build LocalExile.Editor.sln -c Release -m:1 -nodeReuse:false
dotnet test LocalExile.Editor.sln -c Release --no-build
```

## License Disposition

- **Third-party dependencies:** Zero third-party GPL NuGet dependencies across all `LocalExile.Editor.*` projects.
- **First-party project references:** `LocalExile.Editor.Core` references the first-party `LocalExile.Client.AssetPipeline` project (which transitively references first-party `LocalExile.Client.Sdk`). This first-party reference is intentionally kept under LocalExile's own `GPL-3.0-or-later` license.
