// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using SourceGenerators.Tests;
using Xunit;

namespace Microsoft.Interop.Wit.Tests;

public class WitBindingsGeneratorTests
{
    private const string ShapesWit = """
        package test:shapes@1.0.0;

        interface shapes {
          record point { x: s32, y: u64, name: string }
          variant shape { circle(f32), named(string), big(u64), empty }
          resource canvas {
            constructor(size: u32);
            draw: func(p: point) -> result<u8, string>;
          }
          translate: func(p: point, by: list<point>) -> point;
          join: func(a: shape) -> shape;
          many: async func(p: point, q: point) -> result<_, string>;
          few: async func(a: u8, b: f64);
        }

        world app {
          import shapes;
          import now: func() -> u64;
          export read: async func(path: string) -> tuple<stream<u8>, future<result<_, string>>>;
          export add: func(a: u32, b: u32) -> u32;
        }
        """;

    private const string ShapesExports = """
        namespace Test.Shapes
        {
            using System.IO;
            using System.Threading.Tasks;

            static partial class AppExports
            {
                public static async partial Task<(Stream, Task)> ReadAsync(string path) => (new MemoryStream(), Task.CompletedTask);
                public static partial uint Add(uint a, uint b) => (uint)Shapes.Translate(new Shapes.Point((int)a, b, ""), []).X;
            }
        }
        """;

    [Fact]
    public void ImportsMatchCanonicalAbi()
    {
        string[] imports = GetNativeMethods(Generate(ShapesWit).Compilation, "DllImportAttribute");

        // A point is flattened to four values, and a stream or future is a handle.
        Assert.Contains("test:shapes/shapes@1.0.0 [constructor]canvas: int (int)", imports);
        Assert.Contains("test:shapes/shapes@1.0.0 [resource-drop]canvas: void (int)", imports);
        Assert.Contains("test:shapes/shapes@1.0.0 [method]canvas.draw: void (int, int, long, int, int, void*)", imports);
        Assert.Contains("test:shapes/shapes@1.0.0 translate: void (int, long, int, int, int, int, void*)", imports);
        // The values of the cases share their places, so the first one holds a float, a pointer or a long.
        Assert.Contains("test:shapes/shapes@1.0.0 join: void (int, long, int, void*)", imports);
        // Asynchronous calls pass more than four values in memory.
        Assert.Contains("test:shapes/shapes@1.0.0 [async-lower]many: uint (void*, void*)", imports);
        Assert.Contains("test:shapes/shapes@1.0.0 [async-lower]few: uint (int, double)", imports);
        Assert.Contains("$root now: long ()", imports);
        Assert.Contains("[export]$root [task-return]read: void (int, int)", imports);
        // These are numbered by their position in the signature of the function.
        Assert.Contains("[export]$root [stream-new-0]read: long ()", imports);
        Assert.Contains("[export]$root [async-lower][future-write-1]read: uint (int, void*)", imports);
    }

    [Fact]
    public void ExportsMatchCanonicalAbi()
    {
        string[] exports = GetNativeMethods(Generate(ShapesWit).Compilation, "UnmanagedCallersOnlyAttribute");

        Assert.Equal(
            ["[async-lift]read: int (int, int)", "[callback][async-lift]read: int (int, int, uint)", "add: int (int, int)"],
            exports.Where(static export => !export.StartsWith("cabi_", StringComparison.Ordinal)));
    }

    [Fact]
    public void ExportsNeedAnImplementation()
    {
        Assert.Empty(GetErrors(Generate(ShapesWit, ShapesExports).Compilation));
        Assert.All(GetErrors(Generate(ShapesWit).Compilation), static error => Assert.Equal("CS8795", error.Id));
        Assert.Equal(2, GetErrors(Generate(ShapesWit).Compilation).Length);
    }

    [Theory]
    // A list with a fixed length contains its elements.
    [InlineData("f: func(a: list<u16, 3>) -> list<u8, 4>", "a:b/i f: void (int, int, int, void*)")]
    [InlineData("f: func(a: list<u64, 17>)", "a:b/i f: void (void*)")]
    [InlineData("f: async func(a: tuple<u8, list<f32, 3>>)", "a:b/i [async-lower]f: uint (int, float, float, float)")]
    [InlineData("f: func(a: result<list<u8, 2>, u64>)", "a:b/i f: void (int, long, int)")]
    // A map is a list.
    [InlineData("f: func(a: map<string, u64>, b: u8) -> map<char, bool>", "a:b/i f: void (int, int, int, void*)")]
    [InlineData("f: func(a: error-context) -> error-context", "a:b/i f: int (int)")]
    [InlineData("f: func(a: error-context) -> error-context", "$root [error-context-drop]: void (int)")]
    [InlineData("resource r { constructor(a: u8) -> result<r, string>; }", "a:b/i [constructor]r: void (int, void*)")]
    [InlineData("type %u8 = string; f: func(a: %u8, b: u8)", "a:b/i f: void (int, int, int)")]
    [InlineData("p: get() -> u64; p: set(v: u64) -> result<_, string>", "a:b/i [get]p: long ()")]
    [InlineData("p: get() -> u64; p: set(v: u64) -> result<_, string>", "a:b/i [set]p: void (long, void*)")]
    [InlineData("resource r { p: static get() -> u8; q: get() -> string; }", "a:b/i [static][get]r.p: int ()")]
    [InlineData("resource r { p: static get() -> u8; q: get() -> string; }", "a:b/i [method][get]r.q: void (int, void*)")]
    public void TypesHaveTheLayoutOfTheCanonicalAbi(string item, string import)
    {
        (Compilation compilation, ImmutableArray<Diagnostic> diagnostics) = Generate($"package a:b; interface i {{ {item}{(item[^1] == '}' ? "" : ";")} }} world w {{ import i; export i; }}");

        Assert.Empty(diagnostics);
        Assert.Contains(import, GetNativeMethods(compilation, "DllImportAttribute"));
        // Only the implementations of the exports are missing.
        Assert.All(GetErrors(compilation), static error => Assert.Contains(error.Id, new[] { "CS8795", "CS9248", "CS9275" }));
    }

    [Fact]
    public void TypesHaveNaturalSignatures()
    {
        const string Wit = """
            package a:b;
            interface i {
              resource r { constructor(name: string) -> result<r, string>; size: get() -> u32; size: set(value: u32) -> result<_, error-context>; }
              f: async func(a: map<string, list<u8, 4>>) -> result<_, error-context>;
            }
            world w { import i; }
            """;
        const string Source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using A.B;
            using WitBindings;
            class C
            {
                static async Task<string> M()
                {
                    using var r = new I.R("name");
                    r.Size += 2;
                    try { await I.FAsync(new Dictionary<string, byte[]> { ["a"] = [1, 2, 3, 4] }); return ""; }
                    catch (WitException<WitErrorContext> e) { return e.Error.DebugMessage; }
                }
            }
            """;

        Assert.Empty(GetErrors(Generate(Wit, Source).Compilation));
        // Apps import everything that is declared, and hosts don't need to have these functions.
        Assert.DoesNotContain("error-context", string.Concat(GetNativeMethods(Generate(ShapesWit).Compilation, "DllImportAttribute")));
    }

    [Fact]
    public void InterfaceCanBeImportedWithSeveralNames()
    {
        const string Wit = """
            package a:b;
            interface store { resource bucket { get: func() -> u8; } open: func() -> bucket; }
            world w { import primary: store; import secondary: store; import store; export store: store; }
            """;
        const string Source = """
            namespace A.B.Exports
            {
                static partial class Store
                {
                    public static partial Bucket Open() => new();
                    sealed partial class Bucket { public partial byte Get() { using var b = Primary.Open(); return b.Get(); } }
                }
            }
            """;

        Compilation compilation = Generate(Wit, Source).Compilation;
        Assert.Empty(GetErrors(compilation));
        string[] imports = GetNativeMethods(compilation, "DllImportAttribute");
        Assert.Contains("primary open: int ()", imports);
        Assert.Contains("secondary [resource-drop]bucket: void (int)", imports);
        Assert.Contains("a:b/store [method]bucket.get: int (int)", imports);
        Assert.Contains("[export]store [resource-new]bucket: int (int)", imports);
        Assert.Contains("store#open: int ()", GetNativeMethods(compilation, "UnmanagedCallersOnlyAttribute"));
        // These are different resources.
        Assert.NotEmpty(GetErrors(Generate(Wit, Source.Replace("using var b =", "using A.B.Secondary.Bucket b =")).Compilation));

        string type = GetComponentType(compilation);
        Assert.Contains("import %primary: %store;", type);
        Assert.Contains("export %store: %store;", type);
    }

    [Fact]
    public void WorldCanBeIncludedWithOtherNames()
    {
        (Compilation compilation, ImmutableArray<Diagnostic> diagnostics) = Generate(
            ("wit/app.wit", "package a:app; world app { include b:lib/base with { f as f2, i as i2, s as s2 } export f: func(); }"),
            ("wit/deps/lib.wit", """
                package b:lib;
                interface store { type t = u64; get: func() -> t; }
                world base {
                  use store.{t as time};
                  record pair { a: time, b: u8 }
                  import f: func(p: pair) -> time;
                  import i: interface { g: func(); }
                  export s: store;
                }
                """));

        Assert.Empty(diagnostics);
        string[] imports = GetNativeMethods(compilation, "DllImportAttribute");
        Assert.Contains("$root f2: long (long, int)", imports);
        Assert.Contains("i2 g: void ()", imports);
        Assert.Equal(["f: void ()", "s2#get: long ()"], GetNativeMethods(compilation, "UnmanagedCallersOnlyAttribute"));
        string type = GetComponentType(compilation);
        Assert.Contains("use b:lib/store.{%t as %time};", type);
        Assert.Contains("export %s2: b:lib/store;", type);
    }

    [Fact]
    public void ComponentTypeContainsOnlyPackagesThatTheLinkerDoesNotKnow()
    {
        string type = GetComponentType(Generate(
            ("wit/app.wit", "package a:app; world app { import b:lib/things@0.1.0; import wasi:clocks/monotonic-clock@0.3.0; }"),
            ("wit/deps/lib.wit", "package b:lib@0.1.0; interface things { do: func(); }"),
            ("wit/deps/clocks.wit", "package wasi:clocks@0.3.0; interface monotonic-clock { now: func() -> u64; }"))
            .Compilation);

        Assert.Contains("import wasi:clocks/monotonic-clock@0.3.0;", type);
        Assert.Contains("package b:lib@0.1.0", type);
        Assert.DoesNotContain("package wasi:clocks", type);
    }

    [Fact]
    public void WorldMustBeChosenIfThereAreSeveral()
    {
        const string Wit = "package a:b; world one { import f: func(); } world two { import g: func(); }";

        Assert.Equal("WIT0001", Assert.Single(Generate(Wit).Diagnostics).Id);

        (Compilation compilation, ImmutableArray<Diagnostic> diagnostics) = Generate([("a.wit", Wit)], "", "two");
        Assert.Empty(diagnostics);
        Assert.Contains("$root g: void ()", GetNativeMethods(compilation, "DllImportAttribute"));
    }

    [Theory]
    [InlineData("package a:b;\nworld w {\n  import f: func(a: strin);\n}", "'strin'", 2, 20)]
    [InlineData("package a:b;\nworld w {\n  import c:d/e@1.0.0;\n}", "'c:d@1.0.0'", 2, 9)]
    [InlineData("package a:b;\nworld w {\n  import nothing;\n}", "'nothing'", 2, 9)]
    [InlineData("package a:b;\ninterface i {\n  type t = list<t>;\n}\nworld w { import i; }", "'t'", 2, 16)]
    [InlineData("package a:b;\ninterface i {\n  record r { next: option<r> }\n  f: func(a: r);\n}\nworld w { import i; }", "'r'", 2, 26)]
    [InlineData("package a:b;\ninterface i {\n  variant v { many(list<w>) }\n  type w = v;\n}\nworld x { export i; }", "'v'", 3, 11)]
    [InlineData("package a:b;\ninterface i { use j.{t}; }\ninterface j { use i.{t}; f: func(a: t); }\nworld w { import j; }", "'t'", 2, 18)]
    [InlineData("package a:b;\ninterface i { f: func() }", "';'", 1, 24)]
    [InlineData("package a:b;\n/* world w {}", "comment", 1, 0)]
    [InlineData("world w {}", "package", 0, 0)]
    [InlineData("package a:b;\ninterface i {\n  f: func(a: list<u8, 0>);\n}\nworld w { import i; }", "'0'", 2, 22)]
    [InlineData("package a:b;\ninterface i {\n  f: func(a: map<f32, u8>);\n}\nworld w { import i; }", "keys", 2, 17)]
    [InlineData("package a:b;\ninterface i {\n  resource r { constructor() -> result<u8>; }\n}\nworld w { import i; }", "'r'", 2, 32)]
    [InlineData("package a:b;\nworld v { include w; }\nworld w { include v; }", "includes itself", 1, 18)]
    [InlineData("package a:b;\nworld v { import f: func(); }\nworld w {\n  include v;\n  import f: func();\n}", "'f'", 4, 12)]
    public void ErrorsHaveAPosition(string wit, string message, int line, int column)
    {
        Diagnostic diagnostic = Assert.Single(Generate([("a.wit", wit)], source: "", world: wit.Contains("world v") ? "w" : "").Diagnostics);

        Assert.Equal("WIT0001", diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage());
        FileLinePositionSpan span = diagnostic.Location.GetLineSpan();
        Assert.Equal(("a.wit", new LinePosition(line, column)), (span.Path, span.StartLinePosition));
    }

    private static string[] GetNativeMethods(Compilation compilation, string attributeName) =>
        compilation.GetSymbolsWithName(static _ => true, SymbolFilter.Member).OfType<IMethodSymbol>()
            .SelectMany(method => method.GetAttributes()
                .Where(attribute => attribute.AttributeClass!.Name == attributeName)
                .Select(attribute =>
                {
                    string entryPoint = (string)attribute.NamedArguments.Single(static argument => argument.Key == "EntryPoint").Value.Value!;
                    string module = attribute.ConstructorArguments is [TypedConstant argument] ? $"{argument.Value} " : "";
                    return $"{module}{entryPoint}: {method.ReturnType} ({string.Join(", ", method.Parameters.Select(static parameter => parameter.Type))})";
                }))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string GetComponentType(Compilation compilation)
    {
        AttributeData attribute = compilation.Assembly.GetAttributes().Single(static attribute => attribute.AttributeClass!.Name == "AssemblyMetadataAttribute");
        Assert.Equal("WasmComponentType", attribute.ConstructorArguments[0].Value);
        return (string)attribute.ConstructorArguments[1].Value!;
    }

    private static Diagnostic[] GetErrors(Compilation compilation) =>
        compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();

    private static (Compilation Compilation, ImmutableArray<Diagnostic> Diagnostics) Generate(string wit, string source = "") =>
        Generate([("a.wit", wit)], source, world: "");

    private static (Compilation Compilation, ImmutableArray<Diagnostic> Diagnostics) Generate(params (string Path, string Text)[] files) =>
        Generate(files, source: "", world: "");

    private static (Compilation Compilation, ImmutableArray<Diagnostic> Diagnostics) Generate((string Path, string Text)[] files, string source, string world)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "test",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            LiveReferencePack.GetMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));

        CSharpGeneratorDriver
            .Create([new WitBindingsGenerator().AsSourceGenerator()], files.Select(static file => new WitText(file.Path, file.Text)), parseOptions, new WorldOptionsProvider(world))
            .RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out ImmutableArray<Diagnostic> diagnostics);
        return (output, diagnostics);
    }

    private sealed class WitText(string path, string text) : AdditionalText
    {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }

    private sealed class WorldOptionsProvider(string world) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new WorldOptions("");

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new WorldOptions(world);
    }

    private sealed class WorldOptions(string world) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
        {
            value = key == "build_metadata.AdditionalFiles.WitWorld" ? world : null;
            return value is not null;
        }
    }
}