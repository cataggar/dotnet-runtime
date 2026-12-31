# Bindings for WIT files

This is a prototype of a source generator that makes C# bindings for the imports and exports of a WebAssembly component. It
is not part of an SDK or a package. It needs WASI 0.3, CoreCLR and .NET's event loop for WASI.

```xml
<ItemGroup>
  <Wit Include="wit\**\*.wit" World="app" />
</ItemGroup>

<Import Project="$(RepoRoot)src\wasm\wasi\bindings\WitBindings.InTree.targets" />
```

The [`wit-exports`](../../../samples/wasm/wasi/wit-exports) sample shows how to use it. `World` can be omitted if there is
only one. Packages that the others depend on belong in a folder `deps`. An error in a WIT file is reported as `WIT0001` with
its position.

## How WIT is represented in C#

| WIT | C# |
| --- | --- |
| `interface types` of `package wasi:http` | `static partial class Wasi.Http.Types` |
| Imported function | Static method |
| Exported function | `static partial` method that the app implements. The compiler reports those that are missing. |
| `async func` | Method that returns a `Task`. Imports have a `CancellationToken`. |
| `result<T, E>` that a function returns | `T`, or a `WitException<E>` |
| `list<T>` | `T[]` |
| `option<T>` | `T?`, or `WitOption<T>` if it is nested |
| `record`, `enum`, `flags`, `tuple` | `readonly record struct`, `enum`, `enum` with `[Flags]`, tuple |
| `variant` | Abstract record with a nested record for each case |
| `stream<u8>` | `Stream` |
| `stream<T>` | `IAsyncEnumerable<T>` |
| `future<T>`, `future<result<T, E>>` | `Task<T>` |
| Imported `resource` | Class that is `IDisposable` |
| Exported `resource` | `partial` class that the app implements |

## Limitations

- `map`, `error-context`, lists with a fixed length, constructors that can fail, `include` with other names, and `flags`
  with more than 32 cases are not supported.
- Only an asynchronous export can be called first. See [Asynchronous exports](../README.md#asynchronous-exports).
- The linker must know the packages of WASI 0.3, because the bindings leave them out of the component type.

## Tests

```
dotnet build src/wasm/wasi/bindings/WitBindingsGenerator.Tests
dotnet test src/wasm/wasi/bindings/WitBindingsGenerator.Tests --no-build
```