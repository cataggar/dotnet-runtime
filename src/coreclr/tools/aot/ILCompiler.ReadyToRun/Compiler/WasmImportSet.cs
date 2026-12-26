// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;

namespace ILCompiler
{
    /// <summary>
    /// WebAssembly imports of P/Invokes with WasmImportLinkage, given as <c>--exclude-wasm-import</c> entries. An entry
    /// names a whole module, or a single import as <c>module!name</c>.
    /// </summary>
    public sealed class WasmImportSet(IEnumerable<string> entries)
    {
        private readonly HashSet<string> _entries = new(entries, StringComparer.Ordinal);

        public bool Contains(string module, string name) => _entries.Contains(module) || _entries.Contains($"{module}!{name}");
    }
}
