# .NET as a WebAssembly component

A net with ".NET" on it, for the live demo on <https://wazig.dev/>. The threads, the wind, and the light are C#, which is compiled to WebAssembly and runs in .NET inside the component.

This branch has no history in common with the .NET runtime. It only holds this example.

## Try it

1. Install [zabt](https://github.com/wazig-dev/zabt) 1.0.0-beta.3 or newer, a set of WebAssembly tools, with [ghr](https://cataggar.github.io/ghr/):

   ```sh
   ghr install wazig-dev/zabt
   ```

2. Download the component (7 MB) with zabt, which saves it as `visuals-dotnet.wasm`:

   ```sh
   zabt oci pull ghcr.io/wazig-dev/visuals-dotnet:0.1.0
   ```

3. Open <https://wazig.dev/>, and drag and drop `visuals-dotnet.wasm` onto the page.

Push the net with the pointer, or press to grab it and pull. It slips away when you pull too far. The sliders change its threads, size, wind, and tension, and the sparks that run along the threads. You can put other visuals below, or the Kaleidoscope on top.

The reference does not work in the OCI tab of the page, because GHCR does not let web pages download from it.

## Build it

You need Linux with [what .NET needs to build itself](https://github.com/dotnet/runtime/blob/main/docs/workflow/requirements/linux-requirements.md), and [wazig](https://github.com/wazig-dev/wazig) 1.0.0-beta.3 or newer:

```sh
sh build.sh
node test.mjs visuals-dotnet.wasm
```

It builds .NET from the branch [`cataggar-wasi-component-research`](https://github.com/cataggar/dotnet-runtime/pull/2), which links .NET apps as WASI 0.3 components with wazig.

| File | What it does |
| --- | --- |
| `visual/Net.cs` | The net: how it moves, and how it looks from the front |
| `visual/Letters.cs` | ".NET", cut into pieces that lie on the net |
| `visual/Picture.cs`, `visual/Scene.cs` | Draw the net, the letters, and the sparks as shapes |
| `visual/Raster.cs` | Turns the shapes into pixels, for hosts that only take those |
| `visual/Component.cs` | The functions of the interface in `visual/visual.wit`, [`wazig:visual`](https://github.com/wazig-dev/wazig.dev/blob/main/wit/visual.wit) |
| `visual/host.cpp` | Starts .NET with the assemblies that are in the component |
| `visual/Visual.csproj`, `visual/embed.zig` | Compile the C#, and put the assemblies into the host |
| `pack.zig` | Makes the component run without WASI |
| `test.mjs` | Draws some frames with the loader of the page |

## Write your own

Replace `Picture.cs` and the parameters in `Component.cs`. .NET starts in about 0.1 seconds, and draws 4,500 shapes in less than a millisecond. The component contains only what the C# uses, so more of .NET makes it larger.

The page gives components nothing but the size, the time, the pointer, and the sliders. `pack.zig` therefore answers what .NET asks WASI for when it starts. Everything else stops the visual:

- There are no files, no sockets, no threads, and no `Console`.
- `DateTime.UtcNow` is always in 1970. Use the time of the frame.
- `new Random()` gives the same numbers each time.
- An exception that nothing catches shows up as "It crashed: unreachable". To see the message, run the component from before `pack.zig`:

  ```sh
  wasmtime run -W exceptions=y -S p3 --invoke 'describe()' \
      runtime/src/samples/wasm/wasi/visual/bin/wasi-wasm/AppBundle/managed/corerun
  ```

## License

The code is under the [MIT license](LICENSE.TXT), like .NET. `visuals-dotnet.wasm` contains .NET, and with it [software of others](https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT).

.NET is a trademark of Microsoft. This is an experiment, and not an official .NET project.

This example was written with GitHub Copilot (AI-generated content).
