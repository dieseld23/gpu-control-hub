# Contributing

- Build and test: `dotnet test Hub.slnx` (the .NET 10 SDK). The window: `dotnet build src/Hub.App`.
- Write the test first: every change to `Hub.Core` comes with a test in `tests/Hub.Core.Tests` that failed before it.
- The hub names no app: apps register themselves. Keep app names out of the code; tests use made-up names
  (Alpha, Bravo, Echo, Zulu…).
- `Hub.Core` holds the rules and has no UI; `Hub.App` is the WinUI 3 window, tray and samplers.
