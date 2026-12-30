#!/bin/sh
# Builds visuals-dotnet.wasm: sh build.sh
#
# Needs wazig 1.0.0-beta.3 or newer, and what .NET needs to build itself on
# Linux: https://github.com/dotnet/runtime/blob/main/docs/workflow/requirements/linux-requirements.md
# The first time takes about ten minutes on 16 cores, because it compiles .NET.
set -eu

# The commit of cataggar/dotnet-runtime to build .NET from. It is from the
# branch cataggar-wasi-component-research.
runtime=92bbccf7d4ba233fcbf840b019300e7085d272c5

here=$(cd "$(dirname "$0")" && pwd)
source=$here/runtime
if [ "$(git -C "$source" rev-parse HEAD 2>/dev/null || true)" != "$runtime" ]; then
    rm -rf "$source"
    git init -q "$source"
    git -C "$source" fetch -q --depth 1 https://github.com/cataggar/dotnet-runtime.git "$runtime"
    git -C "$source" checkout -q FETCH_HEAD
fi

# The C and C++ compiler for WASI, and the linker.
[ -d "$here/sdk" ] || wazig wasi-sdk "$here/sdk"
export WASI_SDK_PATH="$here/sdk/"

cd "$source"
if [ ! -f artifacts/visual-ready ]; then
    ./build.sh -os wasi -subset clr+libs+host -c Release
    touch artifacts/visual-ready
fi

visual=src/samples/wasm/wasi/visual
rm -rf "$visual" artifacts/obj/wasm/Visual
cp -R "$here/visual" "$visual"
./dotnet.sh publish "$visual/Visual.csproj" -c Release -p:TargetOS=wasi -p:TargetArchitecture=wasm

cd "$here"
app=$source/$visual/bin/wasi-wasm/AppBundle/managed
wazig run pack.zig -- "$app/corerun" "$app/module.wasm" visuals-dotnet.wasm
ls -l visuals-dotnet.wasm
