# Experimental WASI support

This directory contains the CoreCLR-WASI app build targets and sample projects. This is not intended for production use, nor is it currently supported.

For WebAssembly documentation, see [WebAssembly Documentation](../../../docs/workflow/wasm-documentation.md).

## Try it out

Here is a quick overview of how to consume published artifacts. Assuming .NET SDK is already installed, you should run:

```
dotnet workload install wasi-experimental
```

This will install the workload for building .NET based WASI apps.
You can start from the sample projects under `src/samples/wasm/wasi`, or author a project that targets `wasi-wasm`, and run it with

```
dotnet run
```

The `runtimeconfig.template.json` contains `perHostConfig` section where wasm hosts can be configured

### Wasi SDK

The workload for the time being doesn't include Wasi SDK, which is responsible for native compilation.
If you don't need to modify runtime configuration, you can omit this step. In case you get:

```
error : Could not find wasi-sdk. Either set $(WASI_SDK_PATH), or use workloads to get the sdk. SDK is required for building native files.
```

you will need to separately download a WASI SDK from https://github.com/WebAssembly/wasi-sdk and point an environment variable `WASI_SDK_PATH` to a location where you extract it.

### Optional build flags

- `WasmSingleFileBundle` - bundle all assets into the `.wasm`. The output file name will match the project name.
- `InvariantGlobalization` - remove globalization support, decrease the publish size.
- More details can be found at https://github.com/dotnet/runtime/blob/main/src/wasm/build/WasmApp.Common.targets and https://github.com/dotnet/runtime/blob/main/src/wasm/wasi/build/WasiApp.targets

## Native linking and ReadyToRun

CoreCLR-WASI links the `wasihost` corehost for each application in
[`WasiApp.CoreCLR.targets`](build/WasiApp.CoreCLR.targets). Crossgen2 generates the call helpers
as a relocatable `callhelpers.o`. The WASI SDK compiles the generated runtime configuration
and, for ReadyToRun, the image buffer before linking those objects into the host.

ReadyToRun compilation is enabled with `/p:PublishReadyToRun=true`. CoreCLR-WASI requires a
composite WebAssembly ReadyToRun image and does not support `WasmSingleFileBundle`.

### WASI 0.3

By default, the host is a WASI 0.2 component. With `/p:WasiVersion=0.3`, it is a WASI 0.3 component, from the
same runtime pack. This is experimental:

- It needs another linker, because the one of the WASI SDK rejects the objects of the runtime pack, which are
  compiled for WASI 0.2. Set `WasiLinkerPath` to a compiler driver that accepts the options of `clang++`. The
  driver also provides the C library, which has to be binary compatible with wasi-libc for WASI 0.2.
- The per-application sources are still compiled with the `clang++` of `WASI_SDK_PATH`, and linked with its C++
  libraries.
- The runtime and the framework only import WASI 0.3 interfaces. Application code can't wait for WASI 0.2
  pollables, such as those of generated bindings for WASI 0.2 interfaces.
- `HttpResponseMessage.TrailingHeaders` is not set, as with WASI 0.2.

[wazig](https://github.com/wazig-dev/wazig) works, since v1.0.0-beta.4. It can write a directory
with the layout of the WASI SDK, which contains the linker driver:

```
wazig wasi-sdk <directory>
```

Set `WasiLinkerPath` to `<directory>/bin/wazig-linker`, or `wazig-linker.exe` on Windows. `WASI_SDK_PATH` can be the
WASI SDK or `<directory>/`, with the slash at the end.

For WASI 0.2, the directory works as `WASI_SDK_PATH` too, without `WasiLinkerPath`, but not for apps that use
`System.Net.Sockets`. .NET waits for sockets there with internal functions of wasi-libc, which wazig doesn't have, and
throws `PlatformNotSupportedException`. Use WASI 0.3 for these apps, or the WASI SDK.

Run the component with the WASI 0.3 support of Wasmtime turned on:

```
wasmtime run -W exceptions=y -S p3,http --dir . corerun <app>.dll
```

#### Asynchronous exports

`wasi:cli/run` returns to the host while an asynchronous `Main` waits. An app can export other functions in the same
way. The host can then call them again while earlier calls wait, and all calls run in one instance of the runtime. The
[`http-handler-p3`](../../samples/wasm/wasi/http-handler-p3) sample is an HTTP server that exports `wasi:http/handler`:

```
wasmtime serve -W exceptions=y -S p3,cli,http --dir . corerun
```

- An export is an `[UnmanagedCallersOnly]` method whose entry point has the name of the function in the canonical ABI, such
  as `[async-lift]wasi:http/handler@0.3.0#handle`. As with NativeAOT, set `WasmComponentTypeWit` to a WIT file with the
  world. An assembly can also contain that text in an `AssemblyMetadata` attribute with the key `WasmComponentType`. The
  exports initialize the runtime, so `Main` doesn't have to run.
- Only an asynchronous export can be called first. The runtime reads files when it starts, and WASI 0.3 doesn't let a
  synchronous export wait. For the same reason, a synchronous export fails if it needs an assembly that isn't loaded yet.
- Managed code can't implement the `cabi_post_` functions, because the component model doesn't let them call imports.
- With ReadyToRun, `wasmtime serve` also needs `-O pooling-allocator=n`, because the image is too large for the default
  limits.
- The sample contains the bindings. The generator of `wit-bindgen` for C# doesn't use the event loop of .NET, so exports
  can't wait for `Task.Delay`, for example.
- [`bindings`](bindings/README.md) has a prototype of a source generator for WIT files that does. The
  [`wit-exports`](../../samples/wasm/wasi/wit-exports) sample uses it.

#### Threads

With the cooperative threads of WASI 0.3, `Thread`, the thread pool and blocking calls work, such as `Task.Wait`, `lock` and
the synchronous methods of `Socket`. They need a build of .NET for threads:

```
export WASI_SDK_PATH=<directory>/ WasmEnableThreads=true
./build.sh -os wasi -subset clr.runtime+clr.corelib+clr.nativecorelib+clr.tools+libs+host.native -c Debug /p:WasmEnableThreads=true /p:WasiLinkerPath=<directory>/bin/wazig-linker
```

`<directory>` has to be one that `wazig wasi-sdk` wrote, because the WASI SDK only has these threads in an experimental
sysroot with another ABI. Delete `artifacts` before you switch between the builds with and without threads.

Publish the app with `/p:WasmEnableThreads=true` too, which implies WASI 0.3, and turn the threads on in Wasmtime:

```
wasmtime run -W exceptions=y,component-model-threading=y -S p3,http,max-fibers=1000 --dir . corerun <app>.dll
```

- Only one thread runs at a time, so an app doesn't get faster with more threads. `Environment.ProcessorCount` is 1.
- Wasmtime ends an app that has more threads than `max-fibers`. By default, Wasmtime 51 only has room for about 60.
- The host switches to another thread when one blocks or yields. The interpreter also yields in loops, so a loop that waits
  for another thread doesn't block the app. Native code has to yield itself.
- Other exports than `wasi:cli/run`, such as those of HTTP servers, need wazig v1.0.0-beta.6 or later. All exports run on
  the main thread, one at a time. If one of them blocks, the host can't call another one until it has returned. So use
  `async` methods there, or move the blocking calls to the thread pool.
- ReadyToRun isn't supported.

For more detailed WASI build and configuration guidance, see the [WASI build documentation](../../../docs/workflow/building/libraries/webassembly-instructions.md).

## How it works

The application bundle contains the managed framework and application assemblies alongside a
per-application linked `wasihost` CoreCLR host. Wasmtime loads the component and the host starts
CoreCLR using the bundled managed framework.

## How to build the runtime

on Linux:
```.sh
./build.sh -bl -os wasi -subset clr+libs+host -c Debug
```

And you can use that runtime pack when building outside of the `dotnet/runtime` tree by overriding the runtime pack via


```xml
    <PropertyGroup>
        <DotnetRuntimeRepoRoot>../path/to/dotnet/runtime</DotnetRuntimeRepoRoot>
    </PropertyGroup>
	<ItemGroup>
		<!-- update runtime pack to local build -->
		<ResolvedRuntimePack PackageDirectory="$(DotnetRuntimeRepoRoot)/artifacts/bin/microsoft.netcore.app.runtime.wasi-wasm/Release"
			Condition="'%(ResolvedRuntimePack.FrameworkName)' == 'Microsoft.NETCore.App'" />
	</ItemGroup>
```

### 3. Run it

Finally, you can build and run the sample:

```
./dotnet.sh build /p:TargetOS=wasi /p:Configuration=Debug /t:RunSample src/samples/wasm/wasi/console
```
