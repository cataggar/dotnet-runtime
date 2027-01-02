// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Microsoft.Interop.Wit;

/// <summary>
/// Writes the C# code for a world. It has the types, the signatures and one small class for the layout of each type.
/// Everything else is in the files in Runtime.
/// </summary>
internal sealed class CSharpEmitter
{
    private const string Task = "global::System.Threading.Tasks.Task";
    private const string EntryPoint = "[global::System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = \"";

    private readonly ResolvedWorld _resolved;
    private readonly WitResolver _resolver;
    private readonly HashSet<string> _packagesWithVersions;
    private readonly Dictionary<(WitScope, bool), Binding> _bindings = [];
    private readonly HashSet<string> _bindingNames = new(StringComparer.Ordinal);
    private readonly List<(string Name, string Text)> _files = [];
    private readonly CodeWriter _imports = new();
    private readonly CodeWriter _exports = new();
    private readonly CodeWriter _types = new();
    private readonly CodeWriter _typeClasses = new();
    private readonly Dictionary<string, string> _typeFields = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _typeClassNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _channels = new(StringComparer.Ordinal);
    private readonly Dictionary<ResourceDefinition, string> _exportedResourceIndexImports = [];
    private int _importCount;
    private int _exportCount;
    private bool _usesErrorContext;

    // The function whose types are converted now. Its name is a part of the names of the functions for its streams and futures.
    private Binding _binding = null!;
    private List<ChannelType> _functionChannels = [];
    private string _functionName = "";

    private CSharpEmitter(ResolvedWorld resolved, WitResolver resolver)
    {
        _resolved = resolved;
        _resolver = resolver;
        _packagesWithVersions = [.. resolved.ImportedInterfaces.Concat(resolved.ExportedInterfaces)
            .Where(static @interface => !@interface.HasPlainName)
            .Select(static @interface => @interface.Package).Distinct()
            .GroupBy(static package => $"{package.Namespace}:{package.Name}").Where(static versions => versions.Count() > 1).Select(static versions => versions.Key)];

        // The first one with a name gets it, so the order is always the same.
        foreach (bool hasPlainName in new[] { false, true })
        {
            resolved.ImportedInterfaces.Where(@interface => @interface.HasPlainName == hasPlainName).ToList().ForEach(@interface => GetBinding(@interface, isExport: false));
            resolved.ExportedInterfaces.Where(@interface => @interface.HasPlainName == hasPlainName).ToList().ForEach(@interface => GetBinding(@interface, isExport: true));
        }
    }

    /// <summary>An imported or exported interface, or the functions of the world, and the C# class for it.</summary>
    private sealed class Binding(WitScope scope, bool isExport, string @namespace, string className)
    {
        public WitScope Scope { get; } = scope;
        public bool IsExport { get; } = isExport;
        public string Namespace { get; } = @namespace;
        public string ClassName { get; } = className;
        public string FullName => $"global::{Namespace}.{ClassName}";

        private string Name => (Scope as WitInterface)?.Id ?? "$root";

        /// <summary>The module of the imports that belong to it.</summary>
        public string Module => (IsExport ? "[export]" : "") + Name;

        /// <summary>The start of the names of its exports.</summary>
        public string ExportPrefix => Scope is WitInterface ? Name + "#" : "";
    }

    public static IReadOnlyList<(string Name, string Text)> Emit(ResolvedWorld resolved, WitResolver resolver)
    {
        var emitter = new CSharpEmitter(resolved, resolver);
        emitter.EmitWorld();
        emitter.AddRuntimeFile("WitRuntime");
        if (emitter._usesErrorContext)
        {
            // Apps import all functions that are declared, so this is only there if it's necessary.
            emitter.AddRuntimeFile("WitErrorContext");
        }

        return emitter._files;
    }

    private void EmitWorld()
    {
        foreach (WitInterface imported in _resolved.ImportedInterfaces)
        {
            EmitScope(GetBinding(imported, isExport: false), imported.Types, imported.Functions);
        }

        foreach (WitInterface exported in _resolved.ExportedInterfaces)
        {
            // The host of the runtime exports this one for Main.
            if (exported.Id != "wasi:cli/run@0.3.0")
            {
                EmitScope(GetBinding(exported, isExport: true), exported.Types, exported.Functions);
            }
        }

        WitWorld world = _resolved.World;
        foreach (WitWorld declaring in _resolved.AllWorlds)
        {
            List<WitFunction> functions = declaring == world ? _resolved.ImportedFunctions : [];
            if (declaring.Types.Count > 0 || functions.Count > 0)
            {
                EmitScope(GetBinding(declaring, isExport: false), declaring.Types, functions);
            }
        }

        if (_resolved.ExportedFunctions.Count > 0)
        {
            EmitScope(GetBinding(world, isExport: true), [], _resolved.ExportedFunctions);
        }

        var writer = new CodeWriter();
        writer.Line("// The linker needs this to make a component.");
        writer.Line($"[assembly: global::System.Reflection.AssemblyMetadata(\"WasmComponentType\", @\"{ComponentTypeWriter.Write(_resolved, _resolver).Replace("\"", "\"\"")}\")]");
        writer.Line();
        writer.Open("namespace WitBindings");
        EmitClass(writer, "internal static class WitBindingTypes", _types);
        EmitClass(writer, "internal static unsafe class WitImports", _imports);
        EmitClass(writer, "internal static unsafe class WitExports", _exports);
        writer.Append(_typeClasses);
        writer.Close();
        AddFile("WitBindings", writer);
    }

    private static void EmitClass(CodeWriter writer, string declaration, CodeWriter members)
    {
        writer.Open(declaration);
        writer.Append(members);
        writer.Close();
        writer.Line();
    }

    private void AddFile(string name, CodeWriter content) =>
        _files.Add((name + ".g.cs", "// <auto-generated/>\n#nullable enable\n#pragma warning disable\n\n" + content));

    private void AddRuntimeFile(string name)
    {
        using Stream stream = typeof(CSharpEmitter).Assembly.GetManifestResourceStream(name + ".cs")!;
        using var reader = new StreamReader(stream);
        _files.Add((name + ".g.cs", reader.ReadToEnd()));
    }

    // ---- Names

    private Binding GetBinding(WitScope scope, bool isExport)
    {
        if (_bindings.TryGetValue((scope, isExport), out Binding? binding))
        {
            return binding;
        }

        WitPackage package = (scope as WitInterface)?.World?.Package ?? scope.Package;
        string ns = $"{Pascal(package.Namespace)}.{Pascal(package.Name)}";
        if (_packagesWithVersions.Contains($"{package.Namespace}:{package.Name}"))
        {
            ns += ".V" + new string([.. package.Version!.Select(static c => char.IsLetterOrDigit(c) ? c : '_')]);
        }

        string className = Pascal(scope.Name);
        if (scope is WitWorld)
        {
            className += isExport ? "Exports" : "Imports";
        }
        else if (scope.Types.Any(type => Pascal(type.Name) == className) || scope.Functions.Any(function => GetMethodName(function, "") == className))
        {
            // A member can't have the name of its class.
            className += "Interface";
        }

        // An interface can be both imported and exported. The name that a world gives to one can also be that of another one.
        while (!_bindingNames.Add($"{ns}.{className}"))
        {
            ns += isExport ? ".Exports" : ".Imports";
        }

        binding = new Binding(scope, isExport, ns, className);
        _bindings.Add((scope, isExport), binding);
        return binding;
    }

    private Binding GetOwner(TypeDefinition definition, bool isExport)
    {
        if (definition.Owner is not WitInterface owner)
        {
            return GetBinding(definition.Owner, isExport: false);
        }

        bool isExported = _resolved.ExportedInterfaces.Contains(owner) && (isExport || !_resolved.ImportedInterfaces.Contains(owner));
        return GetBinding(owner, isExported);
    }

    private string GetTypeName(TypeDefinition definition, bool isExport) => $"{GetOwner(definition, isExport).FullName}.{Pascal(definition.Name)}";

    private static string GetMethodName(WitFunction function, string className)
    {
        string name = Pascal(function.Name) + (function.IsAsync ? "Async" : "");
        return name == className || name is "Dispose" or "Equals" or "GetHashCode" or "GetType" or "ToString" or "MemberwiseClone" or "Finalize" or "ReferenceEquals" or "Handle" or "TakeHandle" ? name + "_" : name;
    }

    private static string GetMemberName(string name, string typeName)
    {
        string member = Pascal(name);
        return member == typeName || member is "Equals" or "GetHashCode" or "GetType" or "ToString" or "MemberwiseClone" or "Clone" or "Deconstruct" or "EqualityContract" or "PrintMembers" ? member + "_" : member;
    }

    private static string Pascal(string name)
    {
        var builder = new StringBuilder();
        foreach (string word in name.Split('-'))
        {
            bool isAcronym = word.Length > 2 && word.All(static c => char.IsUpper(c) || char.IsDigit(c));
            builder.Append(char.ToUpperInvariant(word[0])).Append(isAcronym ? word.Substring(1).ToLowerInvariant() : word.Substring(1));
        }

        return builder.ToString();
    }

    // All names are escaped, because contextual keywords such as 'field' depend on where they are used.
    private static string Camel(string name)
    {
        string pascal = Pascal(name);
        return "@" + char.ToLowerInvariant(pascal[0]) + pascal.Substring(1);
    }

    // ---- C# types

    private string GetCSharpType(WitType? type, bool isExport)
    {
        switch (type)
        {
            case null:
                return "global::WitBindings.WitUnit";
            case PrimitiveType primitive:
                return primitive.Kind switch
                {
                    PrimitiveKind.Bool => "bool",
                    PrimitiveKind.U8 => "byte",
                    PrimitiveKind.S8 => "sbyte",
                    PrimitiveKind.U16 => "ushort",
                    PrimitiveKind.S16 => "short",
                    PrimitiveKind.U32 => "uint",
                    PrimitiveKind.S32 => "int",
                    PrimitiveKind.U64 => "ulong",
                    PrimitiveKind.S64 => "long",
                    PrimitiveKind.F32 => "float",
                    PrimitiveKind.F64 => "double",
                    PrimitiveKind.Char => "global::System.Text.Rune",
                    _ => "string",
                };
            case ListType list:
                // The brackets of an array of arrays are in the other order.
                string element = GetCSharpType(list.Element, isExport);
                int brackets = element.Length;
                while (brackets >= 2 && element[brackets - 1] == ']' && element[brackets - 2] == '[')
                {
                    brackets -= 2;
                }
                return element.Insert(brackets, "[]");
            case MapType map:
                return $"global::System.Collections.Generic.Dictionary<{GetCSharpType(map.Key, isExport)}, {GetCSharpType(map.Value, isExport)}>";
            case ErrorContextType:
                return "global::WitBindings.WitErrorContext";
            case OptionType { Element: OptionType } option:
                return $"global::WitBindings.WitOption<{GetCSharpType(option.Element, isExport)}>";
            case OptionType option:
                return GetCSharpType(option.Element, isExport) + "?";
            case ResultType result:
                return $"global::WitBindings.WitResult<{GetCSharpType(result.Ok, isExport)}, {GetCSharpType(result.Error, isExport)}>";
            case TupleType { Elements.Count: < 2 } tuple:
                return tuple.Elements.Count == 0 ? "global::System.ValueTuple" : $"global::System.ValueTuple<{GetCSharpType(tuple.Elements[0], isExport)}>";
            case TupleType tuple:
                return $"({string.Join(", ", tuple.Elements.Select(element => GetCSharpType(element, isExport)))})";
            case ChannelType { IsStream: true, Element: PrimitiveType { Kind: PrimitiveKind.U8 } }:
                return "global::System.IO.Stream";
            case ChannelType { IsStream: true } stream:
                return $"global::System.Collections.Generic.IAsyncEnumerable<{GetCSharpType(stream.Element, isExport)}>";
            case ChannelType future:
                WitType? value = future.Element is ResultType futureResult ? futureResult.Ok : future.Element;
                return value is null ? Task : $"{Task}<{GetCSharpType(value, isExport)}>";
            case HandleType handle:
                return GetTypeName(handle.Resource, isExport);
            case DefinedType defined:
                return GetTypeName(defined.Definition, isExport);
            default:
                throw new InvalidOperationException();
        }
    }

    private static bool IsClass(WitType type) => type switch
    {
        PrimitiveType primitive => primitive.Kind == PrimitiveKind.String,
        ListType or MapType or ErrorContextType or ChannelType or HandleType => true,
        DefinedType { Definition: CasesDefinition { Kind: CasesKind.Variant } } => true,
        _ => false,
    };

    private string GetReturnType(WitFunction function, bool isExport)
    {
        WitType? type = function.Result is ResultType result ? result.Ok : function.Result;
        string? name = type is null ? null : GetCSharpType(type, isExport);
        return function.IsAsync ? (name is null ? Task : $"{Task}<{name}>") : name ?? "void";
    }

    // ---- WitType<T> objects

    // Returns the expression for the object that converts values of the type.
    private string GetConverter(WitType? type, bool isExport)
    {
        if (type is null or PrimitiveType)
        {
            return "global::WitBindings.WitTypes." + (type is PrimitiveType primitive ? primitive.Kind.ToString() : "Unit");
        }

        string name = GetCSharpType(type, isExport);
        string expression;
        switch (type)
        {
            case ListType { Length: int length } list:
                expression = $"new WitFixedLengthList<{GetCSharpType(list.Element, isExport)}>({GetConverter(list.Element, isExport)}, {length})";
                break;
            case ListType { Element: PrimitiveType { Kind: not (PrimitiveKind.Bool or PrimitiveKind.Char or PrimitiveKind.String) } } list:
                expression = $"new WitBlittableList<{GetCSharpType(list.Element, isExport)}>()";
                break;
            case ListType list:
                expression = $"new WitList<{GetCSharpType(list.Element, isExport)}>({GetConverter(list.Element, isExport)})";
                break;
            case MapType map:
                expression = $"new WitMap<{GetCSharpType(map.Key, isExport)}, {GetCSharpType(map.Value, isExport)}>({GetConverter(map.Key, isExport)}, {GetConverter(map.Value, isExport)})";
                break;
            case ErrorContextType:
                _usesErrorContext = true;
                expression = "new WitErrorContextType()";
                break;
            case OptionType option:
                string optionKind = option.Element is OptionType ? "OfOption" : IsClass(option.Element) ? "OfClass" : "OfStruct";
                expression = $"new WitOption{optionKind}<{GetCSharpType(option.Element, isExport)}>({GetConverter(option.Element, isExport)})";
                break;
            case ResultType result:
                expression = $"new WitResultType<{GetCSharpType(result.Ok, isExport)}, {GetCSharpType(result.Error, isExport)}>({GetConverter(result.Ok, isExport)}, {GetConverter(result.Error, isExport)})";
                break;
            case HandleType handle:
                bool isExportedResource = GetOwner(handle.Resource, isExport).IsExport;
                expression = !isExportedResource ? $"new WitImported{(handle.IsBorrow ? "Borrow" : "Own")}<{name}>(static handle => new {name}(new WitResourceHandle(handle)))" :
                    handle.IsBorrow ? $"new WitExportedBorrow<{name}>()" :
                    $"new WitExportedOwn<{name}>({GetResourceIndexImport(handle.Resource)})";
                break;
            case ChannelType channel:
                expression = GetChannelConverter(channel, isExport);
                break;
            case TupleType tuple:
                expression = $"new {GetRecordClass(name, tuple.Elements, [.. Enumerable.Range(1, tuple.Elements.Count).Select(static i => "Item" + i)], isExport)}()";
                break;
            case DefinedType { Definition: RecordDefinition record }:
                expression = $"new {GetRecordClass(name, CanonicalAbi.GetFieldTypes(record), [.. record.Fields.Select(field => GetMemberName(field.Name, Pascal(record.Name)))], isExport)}()";
                break;
            case DefinedType { Definition: CasesDefinition { Kind: CasesKind.Variant } variant }:
                expression = $"new {GetVariantClass(name, variant, isExport)}()";
                break;
            default:
                expression = $"new WitBlittable<{name}>()";
                break;
        }

        if (!_typeFields.TryGetValue(expression, out string? field))
        {
            field = $"T{_typeFields.Count}";
            _typeFields.Add(expression, field);
            _types.Line($"internal static readonly WitType<{name}> {field} = {expression};");
        }

        return "global::WitBindings.WitBindingTypes." + field;
    }

    private string GetChannelConverter(ChannelType channel, bool isExport)
    {
        string element = GetConverter(channel.Element, isExport);
        string channelObject = $"new {GetChannelClass(channel, element)}()";
        string elementName = GetCSharpType(channel.Element, isExport);
        if (channel.IsStream)
        {
            return channel.Element is PrimitiveType { Kind: PrimitiveKind.U8 } ? $"new WitByteStream({channelObject})" : $"new WitStream<{elementName}>({channelObject}, {element})";
        }

        return channel.Element switch
        {
            null => $"new WitFutureWithoutValue({channelObject})",
            ResultType { Ok: null } result => $"new WitFutureOfResultWithoutValue<{GetCSharpType(result.Error, isExport)}>({channelObject}, {element})",
            ResultType result => $"new WitFutureOfResult<{GetCSharpType(result.Ok, isExport)}, {GetCSharpType(result.Error, isExport)}>({channelObject}, {element})",
            _ => $"new WitFuture<{elementName}>({channelObject}, {element})",
        };
    }

    // The canonical ABI has functions for the streams and futures of each function, but those for one with the same type work too.
    private string GetChannelClass(ChannelType channel, string element)
    {
        string kind = channel.IsStream ? "stream" : "future";
        string key = kind + element;
        if (_channels.TryGetValue(key, out string? className))
        {
            return className;
        }

        className = $"Channel{_channels.Count}";
        _channels.Add(key, className);
        string suffix = $"-{_functionChannels.IndexOf(channel)}]{_functionName}";
        string countParameter = channel.IsStream ? ", int count" : "";
        string countArgument = channel.IsStream ? ", count" : "";

        _typeClasses.Open($"internal sealed unsafe class {className} : WitChannel");
        _typeClasses.Line($"public override long New() => {AddImport("long", $"[{kind}-new{suffix}", "")}();");
        _typeClasses.Line($"public override uint Read(int handle, void* buffer, int count) => {AddImport("uint", $"[async-lower][{kind}-read{suffix}", "int handle, void* buffer" + countParameter)}(handle, buffer{countArgument});");
        _typeClasses.Line($"public override uint Write(int handle, void* buffer, int count) => {AddImport("uint", $"[async-lower][{kind}-write{suffix}", "int handle, void* buffer" + countParameter)}(handle, buffer{countArgument});");
        _typeClasses.Line($"public override uint CancelRead(int handle) => {AddImport("uint", $"[{kind}-cancel-read{suffix}", "int handle")}(handle);");
        _typeClasses.Line($"public override uint CancelWrite(int handle) => {AddImport("uint", $"[{kind}-cancel-write{suffix}", "int handle")}(handle);");
        _typeClasses.Line($"public override void DropReadable(int handle) => {AddImport("void", $"[{kind}-drop-readable{suffix}", "int handle")}(handle);");
        _typeClasses.Line($"public override void DropWritable(int handle) => {AddImport("void", $"[{kind}-drop-writable{suffix}", "int handle")}(handle);");
        _typeClasses.Close();
        _typeClasses.Line();
        return className;
    }

    private string GetRecordClass(string name, IReadOnlyList<WitType> fields, string[] members, bool isExport)
    {
        string[] converters = [.. fields.Select(field => GetConverter(field, isExport))];
        string key = name + string.Concat(converters);
        if (_typeClassNames.TryGetValue(key, out string? className))
        {
            return className;
        }

        className = AddTypeClass(key, name, out CodeWriter writer);
        int[] offsets = CanonicalAbi.GetFieldOffsets(fields);
        EmitLayout(writer, offsets[fields.Count], CanonicalAbi.GetRecordAlignment(fields), fields);

        // Tuples with one element have no literal, and those with more than seven aren't constructed with that many arguments.
        bool isTuple = fields.Count > 1 && name[0] == '(';
        string New(Func<int, string> getField) => $"{(isTuple ? "" : "new ")}{(isTuple ? "" : name)}({string.Join(", ", Enumerable.Range(0, fields.Count).Select(getField))})";
        writer.Line($"public override {name} Load(byte* source, WitCall? call) => {New(i => $"{converters[i]}.Load(source + {offsets[i]}, call)")};");
        writer.Line($"public override {name} Lift(ref WitFlat flat, WitCall? call) => {New(i => $"{converters[i]}.Lift(ref flat, call)")};");
        writer.Open($"public override void Store(byte* destination, {name} value, WitMemory memory)");
        for (int i = 0; i < fields.Count; i++)
        {
            writer.Line($"{converters[i]}.Store(destination + {offsets[i]}, value.{members[i]}, memory);");
        }
        writer.Close();
        writer.Open($"public override void Lower(ref WitFlat flat, {name} value, WitMemory memory)");
        for (int i = 0; i < fields.Count; i++)
        {
            writer.Line($"{converters[i]}.Lower(ref flat, value.{members[i]}, memory);");
        }
        writer.Close();
        EndTypeClass(writer);
        return className;
    }

    private string GetVariantClass(string name, CasesDefinition variant, bool isExport)
    {
        if (_typeClassNames.TryGetValue(name, out string? className))
        {
            return className;
        }

        WitType?[] types = CanonicalAbi.GetCaseTypes(variant);
        string?[] converters = [.. types.Select(type => type is null ? null : GetConverter(type, isExport))];
        string[] cases = [.. variant.Cases.Select(@case => $"{name}.{GetMemberName(@case.Name, Pascal(variant.Name))}")];
        className = AddTypeClass(name, name, out CodeWriter writer);
        var type = new DefinedType(variant);
        EmitLayout(writer, CanonicalAbi.GetSize(type), CanonicalAbi.GetAlignment(type), [type]);
        int payloadOffset = CanonicalAbi.GetPayloadOffset(types.Length, types);
        string tagType = CanonicalAbi.GetDiscriminantSize(types.Length) switch { 1 => "byte", 2 => "ushort", _ => "uint" };

        writer.Open($"public override {name} Load(byte* source, WitCall? call) => *({tagType}*)source switch");
        for (int i = 0; i < types.Length; i++)
        {
            writer.Line($"{i} => new {cases[i]}({(converters[i] is null ? "" : $"{converters[i]}.Load(source + {payloadOffset}, call)")}),");
        }
        writer.Line("_ => throw WitTypes.InvalidCase(),");
        writer.Close(";");

        writer.Open($"public override void Store(byte* destination, {name} value, WitMemory memory)");
        writer.Open("switch (value)");
        for (int i = 0; i < types.Length; i++)
        {
            string store = converters[i] is null ? "" : $"{converters[i]}.Store(destination + {payloadOffset}, value{i}.Value, memory); ";
            writer.Line($"case {cases[i]}{(converters[i] is null ? "" : $" value{i}")}: *({tagType}*)destination = {i}; {store}break;");
        }
        writer.Line("default: throw WitTypes.InvalidCase();");
        writer.Close();
        writer.Close();

        writer.Open($"public override {name} Lift(ref WitFlat flat, WitCall? call)");
        writer.Line("WitFlat payload = flat;");
        writer.Line("flat.Skip(FlatCount);");
        writer.Open("return payload.ReadInt32() switch");
        for (int i = 0; i < types.Length; i++)
        {
            writer.Line($"{i} => new {cases[i]}({(converters[i] is null ? "" : $"{converters[i]}.Lift(ref payload, call)")}),");
        }
        writer.Line("_ => throw WitTypes.InvalidCase(),");
        writer.Close(";");
        writer.Close();

        writer.Open($"public override void Lower(ref WitFlat flat, {name} value, WitMemory memory)");
        writer.Line("WitFlat payload = flat;");
        writer.Line("flat.Skip(FlatCount);");
        writer.Open("switch (value)");
        for (int i = 0; i < types.Length; i++)
        {
            string lower = converters[i] is null ? "" : $"{converters[i]}.Lower(ref payload, value{i}.Value, memory); ";
            writer.Line($"case {cases[i]}{(converters[i] is null ? "" : $" value{i}")}: payload.Write({i}); {lower}break;");
        }
        writer.Line("default: throw WitTypes.InvalidCase();");
        writer.Close();
        writer.Close();
        EndTypeClass(writer);
        return className;
    }

    private string AddTypeClass(string key, string name, out CodeWriter writer)
    {
        string className = $"Type{_typeClassNames.Count}";
        _typeClassNames.Add(key, className);
        writer = new CodeWriter();
        writer.Open($"internal sealed unsafe class {className} : WitType<{name}>");
        return className;
    }

    private void EndTypeClass(CodeWriter writer)
    {
        writer.Close();
        writer.Line();
        _typeClasses.Append(writer);
    }

    private static void EmitLayout(CodeWriter writer, int size, int alignment, IReadOnlyList<WitType> fields)
    {
        writer.Line($"public override int Size => {size};");
        writer.Line($"public override int Alignment => {alignment};");
        writer.Line($"public override int FlatCount => {Flatten(fields).Count};");
    }

    private static List<CoreType> Flatten(IEnumerable<WitType?> types)
    {
        var flat = new List<CoreType>();
        foreach (WitType? type in types)
        {
            CanonicalAbi.Flatten(type, flat);
        }

        return flat;
    }

    // ---- Imports of the core module

    private string AddImport(string returnType, string name, string parameters, string? module = null)
    {
        string method = $"Import{_importCount++}";
        _imports.Line($"[global::System.Runtime.InteropServices.DllImport(\"{module ?? _binding.Module}\", EntryPoint = \"{name}\"), global::System.Runtime.InteropServices.WasmImportLinkage]");
        _imports.Line($"internal static extern {returnType} {method}({parameters});");
        return "global::WitBindings.WitImports." + method;
    }

    private string GetResourceIndexImport(ResourceDefinition resource)
    {
        if (!_exportedResourceIndexImports.TryGetValue(resource, out string? import))
        {
            import = AddImport("int", $"[resource-rep]{resource.Name}", "int handle", GetBinding(resource.Owner, isExport: true).Module);
            _exportedResourceIndexImports.Add(resource, import);
        }

        return import;
    }

    private static string GetCoreTypeName(CoreType type) => type switch { CoreType.I32 => "int", CoreType.I64 => "long", CoreType.F32 => "float", _ => "double" };

    private static string FromFlat(CoreType type, string value) => type switch
    {
        CoreType.I32 => $"unchecked((int){value})",
        CoreType.F32 => $"global::System.BitConverter.Int32BitsToSingle(unchecked((int){value}))",
        CoreType.F64 => $"global::System.BitConverter.Int64BitsToDouble({value})",
        _ => value,
    };

    private static string ToFlat(CoreType type, string value) => type switch
    {
        CoreType.I32 => $"unchecked((uint){value})",
        CoreType.F32 => $"unchecked((uint)global::System.BitConverter.SingleToInt32Bits({value}))",
        CoreType.F64 => $"global::System.BitConverter.DoubleToInt64Bits({value})",
        _ => value,
    };

    // ---- Interfaces

    private void EmitScope(Binding binding, IReadOnlyList<TypeDefinition> types, IReadOnlyList<WitFunction> functions)
    {
        var writer = new CodeWriter();
        writer.Open($"namespace {binding.Namespace}");
        writer.Docs(binding.Scope.Docs);
        writer.Open($"internal static partial class {binding.ClassName}");
        foreach (TypeDefinition type in types)
        {
            EmitType(writer, binding, type);
        }

        EmitFunctions(writer, binding, functions, "");
        writer.Close();
        writer.Close();
        AddFile($"{binding.Namespace}.{binding.ClassName}", writer);
    }

    private void EmitType(CodeWriter writer, Binding binding, TypeDefinition definition)
    {
        string name = Pascal(definition.Name);
        switch (definition)
        {
            case RecordDefinition record:
                writer.Docs(record.Docs);
                foreach (WitField field in record.Fields)
                {
                    writer.Docs(field.Docs, $"param name=\"{GetMemberName(field.Name, name)}\"");
                }
                writer.Line($"internal readonly record struct {name}({string.Join(", ", record.Fields.Select(field => $"{GetCSharpType(field.Type, binding.IsExport)} {GetMemberName(field.Name, name)}"))});");
                break;

            case CasesDefinition { Kind: CasesKind.Variant } variant:
                writer.Docs(variant.Docs);
                writer.Open($"internal abstract record {name}");
                writer.Line($"private {name}() {{ }}");
                foreach (WitCase @case in variant.Cases)
                {
                    writer.Docs(@case.Docs);
                    writer.Line($"internal sealed record {GetMemberName(@case.Name, name)}{(@case.Type is null ? "" : $"({GetCSharpType(@case.Type, binding.IsExport)} Value)")} : {name};");
                }
                writer.Close();
                break;

            case CasesDefinition cases:
                if (cases.Kind == CasesKind.Flags && cases.Cases.Count > 32)
                {
                    throw new WitError($"The flags '{cases.Name}' have more than 32 cases", binding.Scope.Source, 0);
                }

                writer.Docs(cases.Docs);
                if (cases.Kind == CasesKind.Flags)
                {
                    writer.Line("[global::System.Flags]");
                }

                writer.Open($"internal enum {name} : {CanonicalAbi.GetSize(new DefinedType(cases)) switch { 1 => "byte", 2 => "ushort", _ => "uint" }}");
                for (int i = 0; i < cases.Cases.Count; i++)
                {
                    writer.Docs(cases.Cases[i].Docs);
                    writer.Line($"{Pascal(cases.Cases[i].Name)} = {(cases.Kind == CasesKind.Flags ? $"0x{1u << i:x}" : i)},");
                }
                writer.Close();
                break;

            case ResourceDefinition resource:
                EmitResource(writer, binding, resource, name);
                break;

            default:
                return;
        }

        writer.Line();
    }

    private void EmitResource(CodeWriter writer, Binding binding, ResourceDefinition resource, string name)
    {
        _binding = binding;
        writer.Docs(resource.Docs);
        writer.Open($"internal sealed {(binding.IsExport ? "partial " : "")}class {name} : global::WitBindings.{(binding.IsExport ? "WitExportedResource" : "WitImportedResource")}");
        string dropImport = AddImport("void", $"[resource-drop]{resource.Name}", "int handle");
        if (binding.IsExport)
        {
            string newImport = AddImport("int", $"[resource-new]{resource.Name}", "int index");
            writer.Line("/// <summary>Implement this to do something when the resource is disposed of.</summary>");
            writer.Line("partial void OnDispose();");
            writer.Line();
            writer.Line("private protected override void DisposeCore() => OnDispose();");
            writer.Line($"private protected override int NewHandle(int index) => {newImport}(index);");
            _exports.Line($"{EntryPoint}{binding.ExportPrefix}[dtor]{resource.Name}\")]");
            _exports.Line($"internal static void Export{_exportCount++}(int index) => WitExportedResource.Destroy(index);");
            _exports.Line();
        }
        else
        {
            writer.Line($"internal {name}(global::WitBindings.WitResourceHandle handle) : base(handle) {{ }}");
            writer.Line();
        }

        writer.Line($"private protected override void DropHandle(int handle) => {dropImport}(handle);");
        writer.Line();
        EmitFunctions(writer, binding, resource.Functions, name);
        writer.Close();
    }

    // ---- Functions

    private void EmitFunctions(CodeWriter writer, Binding binding, IReadOnlyList<WitFunction> functions, string className)
    {
        foreach (WitFunction function in functions)
        {
            WitFunction? GetAccessor(AccessorKind accessor) => functions.FirstOrDefault(other => other.Accessor == accessor && other.Name == function.Name && other.Kind == function.Kind);
            if (function.Accessor == AccessorKind.Set)
            {
                // It is emitted with the getter.
                if (GetAccessor(AccessorKind.Get) is null)
                {
                    throw new WitError($"The property '{function.Name}' has no getter", binding.Scope.Source, 0);
                }

                continue;
            }

            writer.Docs(function.Docs);
            if (function.Accessor == AccessorKind.Get)
            {
                EmitProperty(writer, binding, function, GetAccessor(AccessorKind.Set), className);
            }
            else if (binding.IsExport)
            {
                string declaration = function.Kind == FunctionKind.Constructor ? className :
                    $"{GetReturnType(function, isExport: true)} {GetMethodName(function, className)}";
                string modifiers = function.Kind is FunctionKind.Constructor or FunctionKind.Method ? "public partial" : "public static partial";
                writer.Line($"{modifiers} {declaration}({GetParameterList(function, isExport: true)});");
                EmitExport(binding, function, className);
            }
            else
            {
                EmitImport(writer, binding, function, className);
            }

            writer.Line();
        }
    }

    private void EmitProperty(CodeWriter writer, Binding binding, WitFunction getter, WitFunction? setter, string className)
    {
        string modifiers = getter.Kind == FunctionKind.Method ? "public" : "public static";
        string declaration = $"{GetReturnType(getter, binding.IsExport)} {GetMethodName(getter, className)}";
        if (binding.IsExport)
        {
            writer.Line($"{modifiers} partial {declaration} {{ get; {(setter is null ? "" : "set; ")}}}");
            EmitExport(binding, getter, className);
            if (setter is not null)
            {
                EmitExport(binding, setter, className);
            }

            return;
        }

        writer.Open($"{modifiers} unsafe {declaration}");
        writer.Open("get");
        EmitImportBody(writer, binding, getter);
        writer.Close();
        if (setter is not null)
        {
            writer.Open("set");
            EmitImportBody(writer, binding, setter);
            writer.Close();
        }
        writer.Close();
    }

    private void StartFunction(Binding binding, WitFunction function)
    {
        _binding = binding;
        _functionName = function.CoreName;
        _functionChannels = [];
        foreach (WitField parameter in function.Parameters)
        {
            CanonicalAbi.FindChannels(parameter.Type, _functionChannels);
        }
        CanonicalAbi.FindChannels(function.Result, _functionChannels);
    }

    private string GetParameterList(WitFunction function, bool isExport) => string.Join(", ",
        function.Parameters.Skip(function.Kind == FunctionKind.Method ? 1 : 0).Select(parameter => $"{GetCSharpType(parameter.Type, isExport)} {Camel(parameter.Name)}"));

    private void EmitImport(CodeWriter writer, Binding binding, WitFunction function, string className)
    {
        const bool IsExport = false;
        string parameters = GetParameterList(function, IsExport);
        string returnType = GetReturnType(function, IsExport);
        if (function.Kind == FunctionKind.Constructor)
        {
            string arguments = string.Join(", ", function.Parameters.Select(static parameter => Camel(parameter.Name)));
            writer.Line($"public {className}({parameters}) : base(CreateHandle({arguments})) {{ }}");
            writer.Line();
            writer.Open($"private static unsafe global::WitBindings.WitResourceHandle CreateHandle({parameters})");
        }
        else
        {
            if (function.IsAsync)
            {
                parameters += (parameters.Length > 0 ? ", " : "") + "global::System.Threading.CancellationToken cancellationToken = default";
            }

            writer.Open($"public {(function.Kind == FunctionKind.Method ? "" : "static ")}unsafe {returnType} {GetMethodName(function, className)}({parameters})");
        }

        EmitImportBody(writer, binding, function);
        writer.Close();
    }

    private void EmitImportBody(CodeWriter writer, Binding binding, WitFunction function)
    {
        const bool IsExport = false;
        StartFunction(binding, function);
        WitType[] parameterTypes = [.. function.Parameters.Select(static parameter => parameter.Type)];
        List<CoreType> flatParameters = Flatten(parameterTypes);
        List<CoreType> flatResult = Flatten([function.Result]);
        bool isIndirect = flatParameters.Count > (function.IsAsync ? CanonicalAbi.MaxFlatAsyncParameters : CanonicalAbi.MaxFlatParameters);
        bool hasResultPointer = function.IsAsync ? function.Result is not null : flatResult.Count > CanonicalAbi.MaxFlatResults;
        string returnType = GetReturnType(function, IsExport);
        if (function.IsAsync)
        {
            writer.Open("if (cancellationToken.IsCancellationRequested)");
            writer.Line($"return {Task}.FromCanceled{(returnType == Task ? "" : returnType.Substring(Task.Length))}(cancellationToken);");
            writer.Close();
        }

        writer.Line("var memory = new global::WitBindings.WitMemory();");
        if (!function.IsAsync)
        {
            writer.Open("try");
        }

        var importParameters = new List<string>();
        var importArguments = new List<string>();
        string GetArgument(int i) => i == 0 && function.Kind == FunctionKind.Method ? "this" : function.Accessor == AccessorKind.Set ? "value" : Camel(function.Parameters[i].Name);
        if (isIndirect)
        {
            int[] offsets = CanonicalAbi.GetFieldOffsets(parameterTypes);
            writer.Line($"byte* parameters = memory.Allocate({offsets[parameterTypes.Length]}, {CanonicalAbi.GetRecordAlignment(parameterTypes)});");
            for (int i = 0; i < parameterTypes.Length; i++)
            {
                writer.Line($"{GetConverter(parameterTypes[i], IsExport)}.Store(parameters + {offsets[i]}, {GetArgument(i)}, memory);");
            }

            importParameters.Add("void* parameters");
            importArguments.Add("parameters");
        }
        else if (flatParameters.Count > 0)
        {
            writer.Line($"long* flat = stackalloc long[{flatParameters.Count}];");
            writer.Line("var flatWriter = new global::WitBindings.WitFlat(flat);");
            for (int i = 0; i < parameterTypes.Length; i++)
            {
                writer.Line($"{GetConverter(parameterTypes[i], IsExport)}.Lower(ref flatWriter, {GetArgument(i)}, memory);");
            }

            for (int i = 0; i < flatParameters.Count; i++)
            {
                importParameters.Add($"{GetCoreTypeName(flatParameters[i])} p{i}");
                importArguments.Add(FromFlat(flatParameters[i], $"flat[{i}]"));
            }
        }

        if (hasResultPointer)
        {
            writer.Line($"byte* result = memory.Allocate({CanonicalAbi.GetSize(function.Result!)}, {CanonicalAbi.GetAlignment(function.Result!)});");
            importParameters.Add("void* result");
            importArguments.Add("result");
        }

        string converter = GetConverter(function.Result, IsExport);
        string importReturnType = function.IsAsync ? "uint" : flatResult.Count == 0 || hasResultPointer ? "void" : GetCoreTypeName(flatResult[0]);
        string import = AddImport(importReturnType, (function.IsAsync ? "[async-lower]" : "") + function.CoreName, string.Join(", ", importParameters));
        string call = $"{import}({string.Join(", ", importArguments)})";
        if (function.IsAsync)
        {
            string complete = $"global::WitBindings.WitAsync.CompleteAsync({call}, memory, {converter}, (nint){(hasResultPointer ? "result" : "0")}, cancellationToken)";
            writer.Line($"return {(function.Result is ResultType ? $"global::WitBindings.WitAsync.GetValueOrThrowAsync({complete})" : complete)};");
        }
        else
        {
            if (function.Kind == FunctionKind.Constructor && function.Result is HandleType)
            {
                writer.Line($"return new global::WitBindings.WitResourceHandle({call});");
            }
            else if (flatResult.Count == 0)
            {
                writer.Line(call + ";");
                if (function.Result is not null)
                {
                    writer.Line("return default;");
                }
            }
            else
            {
                if (hasResultPointer)
                {
                    writer.Line(call + ";");
                }
                else
                {
                    writer.Line($"long flatResult = {ToFlat(flatResult[0], call)};");
                    writer.Line("var flatReader = new global::WitBindings.WitFlat(&flatResult);");
                }

                string value = converter + (hasResultPointer ? ".Load(result, null)" : ".Lift(ref flatReader, null)");
                if (function.Kind == FunctionKind.Constructor)
                {
                    writer.Line($"return new global::WitBindings.WitResourceHandle({value}.GetValueOrThrow().TakeHandle());");
                }
                else
                {
                    writer.Line($"{(returnType == "void" ? "" : "return ")}{value}{(function.Result is ResultType ? ".GetValueOrThrow()" : "")};");
                }
            }

            writer.Close();
            writer.Open("finally");
            writer.Line("memory.Free();");
            writer.Close();
        }
    }

    private void EmitExport(Binding binding, WitFunction function, string className)
    {
        const bool IsExport = true;
        StartFunction(binding, function);
        string method = GetMethodName(function, className);
        string owner = className.Length == 0 ? binding.FullName : $"{binding.FullName}.{className}";
        WitType[] parameterTypes = [.. function.Parameters.Select(static parameter => parameter.Type)];
        List<CoreType> flatParameters = Flatten(parameterTypes);
        List<CoreType> flatResult = Flatten([function.Result]);
        bool isIndirect = flatParameters.Count > CanonicalAbi.MaxFlatParameters;
        bool hasResultPointer = !function.IsAsync && flatResult.Count > CanonicalAbi.MaxFlatResults;
        string resultName = GetCSharpType(function.Result, IsExport);
        string converter = GetConverter(function.Result, IsExport);

        int number = _exportCount++;
        string coreName = (function.IsAsync ? "[async-lift]" : "") + binding.ExportPrefix + function.CoreName;
        string coreReturnType = function.IsAsync ? "int" : hasResultPointer ? "nint" : flatResult.Count == 0 ? "void" : GetCoreTypeName(flatResult[0]);
        string coreParameters = isIndirect ? "nint parameters" : string.Join(", ", flatParameters.Select(static (type, i) => $"{GetCoreTypeName(type)} p{i}"));
        _exports.Line($"{EntryPoint}{coreName}\")]");
        _exports.Open($"internal static {coreReturnType} Export{number}({coreParameters})");
        _exports.Line("var call = new WitCall();");
        if (isIndirect)
        {
            int[] offsets = CanonicalAbi.GetFieldOffsets(parameterTypes);
            for (int i = 0; i < parameterTypes.Length; i++)
            {
                _exports.Line($"{GetCSharpType(parameterTypes[i], IsExport)} a{i} = {GetConverter(parameterTypes[i], IsExport)}.Load((byte*)parameters + {offsets[i]}, call);");
            }

            _exports.Line("global::System.Runtime.InteropServices.NativeMemory.Free((void*)parameters);");
        }
        else if (flatParameters.Count > 0)
        {
            _exports.Line($"long* flat = stackalloc long[] {{ {string.Join(", ", flatParameters.Select(static (type, i) => ToFlat(type, $"p{i}")))} }};");
            _exports.Line("var flatReader = new WitFlat(flat);");
            for (int i = 0; i < parameterTypes.Length; i++)
            {
                _exports.Line($"{GetCSharpType(parameterTypes[i], IsExport)} a{i} = {GetConverter(parameterTypes[i], IsExport)}.Lift(ref flatReader, call);");
            }
        }

        bool isMethod = function.Kind == FunctionKind.Method;
        string arguments = string.Join(", ", Enumerable.Range(0, parameterTypes.Length).Skip(isMethod ? 1 : 0).Select(static i => $"a{i}"));
        string member = $"{(isMethod ? "a0" : owner)}.{method}";
        string invocation = function.Kind == FunctionKind.Constructor ? $"new {owner}({arguments})" : function.Accessor switch
        {
            AccessorKind.Get => member,
            AccessorKind.Set => $"{member} = {arguments}",
            _ => $"{member}({arguments})",
        };
        var result = function.Result as ResultType;
        bool hasValue = (result is null ? function.Result : result.Ok) is not null;
        if (function.IsAsync)
        {
            string task = hasValue ? invocation : $"WitAsync.WithUnitAsync({invocation})";
            if (result is not null)
            {
                task = $"WitAsync.CatchAsync<{GetCSharpType(result.Ok, IsExport)}, {GetCSharpType(result.Error, IsExport)}>(() => {task})";
            }

            _exports.Line($"return WitAsync.StartExport<{resultName}>(call, () => {task}, Return{number});");
            _exports.Close();
            _exports.Line();
            _exports.Line($"{EntryPoint}[callback]{coreName}\")]");
            _exports.Line($"internal static int Callback{number}(int eventCode, int waitable, uint payload) => WitAsync.ContinueExport(eventCode, waitable, payload);");
            _exports.Line();
            EmitTaskReturn(function, number, resultName, converter, flatResult);
            return;
        }

        if (result is not null)
        {
            string function1 = hasValue ? $"() => {invocation}" : $"() => {{ {invocation}; return default; }}";
            _exports.Line($"{resultName} result = WitAsync.Catch<{GetCSharpType(result.Ok, IsExport)}, {GetCSharpType(result.Error, IsExport)}>({function1});");
        }
        else
        {
            _exports.Line(function.Result is null ? $"{invocation};" : $"{resultName} result = {invocation};");
        }

        _exports.Line("call.DropBorrowed();");
        if (flatResult.Count > 0)
        {
            _exports.Line("WitMemory memory = WitMemory.StartResult();");
            if (hasResultPointer)
            {
                _exports.Line($"byte* returned = memory.Allocate({CanonicalAbi.GetSize(function.Result!)}, {CanonicalAbi.GetAlignment(function.Result!)});");
                _exports.Line($"{converter}.Store(returned, result, memory);");
                _exports.Line("return (nint)returned;");
            }
            else
            {
                _exports.Line("long flatResult = 0;");
                _exports.Line("var flatWriter = new WitFlat(&flatResult);");
                _exports.Line($"{converter}.Lower(ref flatWriter, result, memory);");
                _exports.Line($"return {FromFlat(flatResult[0], "flatResult")};");
            }
        }

        _exports.Close();
        _exports.Line();
    }

    private void EmitTaskReturn(WitFunction function, int number, string resultName, string converter, List<CoreType> flatResult)
    {
        bool isIndirect = flatResult.Count > CanonicalAbi.MaxFlatParameters;
        string import = AddImport("void", $"[task-return]{function.CoreName}",
            isIndirect ? "void* result" : string.Join(", ", flatResult.Select(static (type, i) => $"{GetCoreTypeName(type)} p{i}")));
        _exports.Open($"private static void Return{number}({resultName} result)");
        if (flatResult.Count == 0)
        {
            _exports.Line($"{import}();");
        }
        else
        {
            _exports.Line("var memory = new WitMemory();");
            if (isIndirect)
            {
                _exports.Line($"byte* returned = memory.Allocate({CanonicalAbi.GetSize(function.Result!)}, {CanonicalAbi.GetAlignment(function.Result!)});");
                _exports.Line($"{converter}.Store(returned, result, memory);");
                _exports.Line($"{import}(returned);");
            }
            else
            {
                _exports.Line($"long* flat = stackalloc long[{flatResult.Count}];");
                _exports.Line("var flatWriter = new WitFlat(flat);");
                _exports.Line($"{converter}.Lower(ref flatWriter, result, memory);");
                _exports.Line($"{import}({string.Join(", ", flatResult.Select(static (type, i) => FromFlat(type, $"flat[{i}]")))});");
            }

            _exports.Line("memory.Free();");
        }

        _exports.Close();
        _exports.Line();
    }
}

/// <summary>Text with indentation.</summary>
internal sealed class CodeWriter
{
    private readonly StringBuilder _builder = new();
    private int _indentation;

    public void Line(string text = "")
    {
        if (text.Length > 0)
        {
            _builder.Append(' ', _indentation * 4).Append(text);
        }

        _builder.Append('\n');
    }

    public void Open(string text)
    {
        Line(text);
        Line("{");
        _indentation++;
    }

    public void Close(string suffix = "")
    {
        _indentation--;
        Line("}" + suffix);
    }

    public void Append(CodeWriter other)
    {
        foreach (string line in other._builder.ToString().TrimEnd('\n').Split('\n'))
        {
            Line(line);
        }
    }

    /// <summary>Writes documentation comments from a WIT file.</summary>
    public void Docs(string? docs, string element = "summary")
    {
        if (docs is null)
        {
            return;
        }

        Line($"/// <{element}>");
        foreach (string line in docs.TrimEnd('\n').Split('\n'))
        {
            Line("/// " + line.Trim().Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"));
        }
        Line($"/// </{element.Split(' ')[0]}>");
    }

    public override string ToString() => _builder.ToString();
}
