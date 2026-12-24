# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Build Commands

```bash
# Restore, build, and test (standard workflow)
dotnet restore
dotnet build
dotnet test

# Run a single test
dotnet test --filter "FullyQualifiedName~TestMethodName"

# Build specific configuration
dotnet build -c Release
```

## Project Structure

This is a .NET library (`ktsu.AppDataStorage`) for persistent application data storage with JSON serialization. The solution uses:

- **ktsu.Sdk** - Custom SDK providing shared build configuration
- **MSTest.Sdk** - Test project SDK with Microsoft Testing Platform
- Multi-targeting: net10.0, net9.0, net8.0, net7.0, netstandard2.0, netstandard2.1

### Key Files

- `AppDataStorage/AppData.cs` - Single source file containing all library code:
  - `AppData` static class - Helper methods for file operations, JSON serialization config
  - `AppData<T>` generic abstract class - Base class for app data types with save/load functionality

### Dependencies

- `System.IO.Abstractions` - File system abstraction for testability
- `ktsu.Semantics.Paths` - Strongly-typed path classes (`AbsoluteFilePath`, `RelativeDirectoryPath`, `FileName`)
- `ktsu.CaseConverter` - Snake_case conversion for file naming
- `ktsu.RoundTripStringJsonConverter` - JSON serialization support
- `Polyfill` - Provides `Ensure` class for argument validation (e.g., `Ensure.NotNull()`)

## Architecture

### Usage Pattern

Users create a class inheriting from `AppData<T>` to store application settings:

```csharp
public class MyAppData : AppData<MyAppData>
{
    public string Setting { get; set; } = "default";
}

// The shared instance: static QueueSave()/SaveIfRequired() act on this one
var data = MyAppData.Get();
data.Setting = "changed";
MyAppData.QueueSave();

// A separate copy, read from the same file: not the Get() instance, so save it through itself
var copy = MyAppData.LoadOrCreate();
copy.Save();
```

### Key Implementation Details

- Files stored in `%APPDATA%/{AppDomain.FriendlyName}/` as `{class_name_snake_case}.json`
- Thread-safe with lock objects (uses `Lock` type on .NET 9+, `object` on earlier versions)
- Debounced saves via `QueueSave()` / `SaveIfRequired()` (3-second debounce, timed with `Stopwatch.GetTimestamp()` so a wall-clock step back cannot hold a save back). `SaveIfRequired()` also saves once 15 s (`SaveMaxWaitTime`) have passed since the outstanding save was first queued (`FirstQueuedTimestamp`), so `QueueSave()` on every change cannot starve it (ktsu-dev/AppDataStorage#329)
- Whether a save is outstanding is the `HasQueuedSave` flag, set by `QueueSave()` and cleared by a successful `Save()`. It is not `SaveQueuedTime > LastSaveTime`: `DateTime.UtcNow` advances in whole microseconds on macOS, so a queue straight after a save can read the same instant and would be dropped
- Automatic backup files (`.bk` suffix) with timestamped collision handling
- Safe write pattern: write `.tmp` and flush it to disk, then `File.Replace` it over the final file (keeping `.bk` until done), or move it into place when there is no final file yet. On Unix (.NET 8+ builds) a stale `.tmp` is deleted and the new one is created (`CreateNew`) with the existing file's permissions as its `UnixCreateMode`, then set to exactly that mode (which only undoes the umask), so a 0600 file stays 0600 and no other account can open the `.tmp` while it is wider (ktsu-dev/AppDataStorage#380)
- Each settings file belongs to the first `AppData<T>` type that loads or saves it, per file system. A different type that resolves to the same path (two `Settings` classes in different namespaces, or `Gen<int>` and `Gen<string>`) throws `InvalidOperationException` naming both, instead of silently sharing the file (ktsu-dev/AppDataStorage#336)
- Lazy singleton access via `Get()` backed by `Lazy<T>`
- `LoadOrCreate()` reads the file into a new instance on every call and never returns the `Get()` singleton, so the two do not see each other's edits. The static `QueueSave()` / `SaveIfRequired()` act on `Get()` only
- `LoadOrCreate()` overloads support custom subdirectories and file names; `LoadOrCreateIn()` takes an absolute root directory
- `Save()` reads the serialized document back before writing it and throws `JsonException` if it cannot, since `ReferenceHandler.Preserve` writes `$`-prefixed dictionary keys it then refuses to read. A hand-added top-level `"$schema"` is dropped before deserializing, so it loads rather than being archived as corrupt (ktsu-dev/AppDataStorage#376). The read-back copy is discarded with `DiscardWithoutSaving()`, never `Dispose()`: a setter that calls `QueueSave()` queues a save on it during deserialization, and disposing it would save, read back again and overflow the stack (ktsu-dev/AppDataStorage#402)
- Corrupt file recovery: an unreadable, empty or missing main file falls back to `.tmp`, then `.bk`, then creates a fresh instance. An empty main file is archived as `.empty.<timestamp>`, not overwritten. While `LoadOrCreate` deserializes, `QueueSave()` does not hook process exit (`IsDeserializingForLoad`, thread-static): a file that fails partway leaves a half-built instance behind, and a hook would save its half-read values at exit over the recovered file or to the default path. The load hooks the instance it returns if a save was queued (ktsu-dev/AppDataStorage#407)
- A settings file that is a symlink (e.g. into a dotfiles repository) is resolved first (`ResolveLinks`, .NET 6+ builds): the save writes `.tmp`/`.bk` and replaces next to the file the link names, and recovery archives that file, so the link is never replaced by a regular file. A link to a missing file in an existing directory creates it; one into a missing directory fails with `DirectoryNotFoundException` and leaves the link alone (ktsu-dev/AppDataStorage#381)
- Process exit handler ensures queued saves are flushed via `IDisposable`. The handler (`OnProcessExit`) catches and traces a failed save, because `ProcessExit` is one multicast delegate: an exception would crash the process and skip every instance registered after it. `Dispose(bool)` releases the handler and marks the instance disposed in a `finally`, so a failed save does not leave it rooted. An explicit `Dispose()` still throws (ktsu-dev/AppDataStorage#352)
- `Dispose()` on the `Get()` singleton only flushes. It keeps the process-exit handler and does not mark the instance disposed, so one consumer disposing the shared instance cannot stop later queued saves from being written (ktsu-dev/AppDataStorage#379). Other instances unhook the handler on dispose so they can be collected (#311)

### Testing

Tests use `MockFileSystem` from `System.IO.Abstractions.TestingHelpers` with thread-local isolation:

```csharp
// In ClassInitialize - set up factory (each thread gets its own MockFileSystem)
AppData.ConfigureForTesting(() => new MockFileSystem());

// In TestInitialize - clear cached instance for test isolation
AppData.ClearCachedFileSystem();

// In cleanup
AppData.ResetFileSystem();
```

Tests run with `[Parallelize(Scope = ExecutionScope.MethodLevel)]` for parallel execution. Tests using the shared singleton (`Get()`) must be marked `[DoNotParallelize]`.

## CI/CD

Uses `scripts/PSBuild.psm1` PowerShell module for CI pipeline. Version increments are controlled by commit message tags: `[major]`, `[minor]`, `[patch]`, `[pre]`.

## Code Quality

Do not add global suppressions for warnings. Use explicit suppression attributes with justifications when needed, with preprocessor defines only as fallback. Make the smallest, most targeted suppressions possible.
