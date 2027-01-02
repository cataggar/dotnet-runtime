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
| `import primary: store` | `static partial class Primary`, with its own types |
| `async func` | Method that returns a `Task`. Imports have a `CancellationToken`. |
| `name: get() -> T`, `name: set(value: T)` | Property. In an export, it is `partial` and can't be an auto-property. |
| `result<T, E>` that a function returns | `T`, or a `WitException<E>`. This includes constructors and properties. |
| `list<T>` | `T[]` |
| `list<T, 4>` | `T[]`. Passing one on with another length throws an `ArgumentException`. |
| `map<K, V>` | `Dictionary<K, V>` |
| `option<T>` | `T?`, or `WitOption<T>` if it is nested |
| `record`, `enum`, `flags`, `tuple` | `readonly record struct`, `enum`, `enum` with `[Flags]`, tuple |
| `variant` | Abstract record with a nested record for each case |
| `stream<u8>` | `Stream` |
| `stream<T>` | `IAsyncEnumerable<T>` |
| `future<T>`, `future<result<T, E>>` | `Task<T>` |
| `error-context` | `WitErrorContext`, a record with the message. The handle only exists while it's passed on. |
| Imported `resource` | Class that is `IDisposable` |
| Exported `resource` | `partial` class that the app implements |

### Streams and futures

The canonical ABI has a readable and a writable end for each stream and future. `wit-bindgen` has classes for them in C#:
`StreamReader<T>`, `StreamWriter<T>`, `FutureReader<T>` and `FutureWriter<T>`. This generator hides the ends behind types that
.NET already has, so that they work with `await`, `await foreach`, `CopyToAsync`, `HttpClient` and so on:

```csharp
public static partial Task<Stream> DownloadAsync(string name) => Task.FromResult<Stream>(File.OpenRead(name));
```

To return a stream or future, an app returns the `Stream`, `IAsyncEnumerable<T>` or `Task`. The bindings create both ends,
read from it, write to the other component, and close the end. The export stays alive until that is done. A stream that came
from another component and is passed on without reading from it isn't copied.

What the ends can do and these types can't:

- The app doesn't see when the other component has received a value, or that it stopped reading. The bindings then dispose of
  the `Stream` or the enumerator.
- A future is read as soon as it arrives, and can't be dropped before that. The value is copied if the app passes the `Task` on.
- To write when something happens instead of when the other component reads, an app needs a `Pipe` or a `Channel<T>`.

## Limitations

- `@external-id` is not supported. As in the component model itself, `flags` can't have more than 32 cases.
- Features of WIT that are new also need a linker and a host that support them. wazig v1.0.0-beta.6 supports all in this table
  but properties. In Wasmtime 51, `map`, lists with a fixed length, `error-context`, other names for interfaces and properties
  are turned off by default.
- Wasmtime 51 and 52 fail with an internal error when both ends of a stream or future of `error-context` have dropped the value.
- Only an asynchronous export can be called first. See [Asynchronous exports](../README.md#asynchronous-exports).
- With [threads](../README.md#threads), a synchronous export or the destructor of an exported resource can't be called while an
  asynchronous export is running, for example because it blocks. .NET then ends with an error.
- The linker must know the packages of WASI 0.3, because the bindings leave them out of the component type.

## Tests

```
dotnet build src/wasm/wasi/bindings/WitBindingsGenerator.Tests
dotnet test src/wasm/wasi/bindings/WitBindingsGenerator.Tests --no-build
```