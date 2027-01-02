// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;

namespace Microsoft.Interop.Wit;

internal enum PrimitiveKind { Bool, U8, S8, U16, S16, U32, S32, U64, S64, F32, F64, Char, String }

internal abstract class WitType;

internal sealed class PrimitiveType(PrimitiveKind kind) : WitType
{
    public PrimitiveKind Kind { get; } = kind;
}

internal sealed class ListType(WitType element, int? length) : WitType
{
    public WitType Element { get; } = element;

    /// <summary>The number of elements, if the type has a fixed length.</summary>
    public int? Length { get; } = length;
}

internal sealed class MapType(WitType key, WitType value) : WitType
{
    public WitType Key { get; } = key;
    public WitType Value { get; } = value;
}

internal sealed class ErrorContextType : WitType;

internal sealed class OptionType(WitType element) : WitType
{
    public WitType Element { get; } = element;
}

internal sealed class ResultType(WitType? ok, WitType? error) : WitType
{
    public WitType? Ok { get; } = ok;
    public WitType? Error { get; } = error;
}

internal sealed class TupleType(IReadOnlyList<WitType> elements) : WitType
{
    public IReadOnlyList<WitType> Elements { get; } = elements;
}

/// <summary>A stream or a future.</summary>
internal sealed class ChannelType(bool isStream, WitType? element) : WitType
{
    public bool IsStream { get; } = isStream;
    public WitType? Element { get; } = element;
}

internal sealed class HandleType(ResourceDefinition resource, bool isBorrow) : WitType
{
    public ResourceDefinition Resource { get; } = resource;
    public bool IsBorrow { get; } = isBorrow;
}

/// <summary>A record, variant, enum or flags.</summary>
internal sealed class DefinedType(TypeDefinition definition) : WitType
{
    public TypeDefinition Definition { get; } = definition;
}

/// <summary>A type with the name that it has in the source, before names are resolved.</summary>
internal sealed class UnresolvedType(string name, bool isBorrow, int position) : WitType
{
    public string Name { get; } = name;
    public bool IsBorrow { get; } = isBorrow;
    public int Position { get; } = position;
}

/// <summary>An interface or a world, which both have types and functions.</summary>
internal abstract class WitScope(WitPackage package, string name, string? docs, WitSource source)
{
    public WitPackage Package { get; } = package;
    public string Name { get; } = name;
    public string? Docs { get; } = docs;
    public WitSource Source { get; } = source;
    public List<TypeDefinition> Types { get; } = [];
    public List<WitFunction> Functions { get; } = [];
    public List<UseDeclaration> Uses { get; } = [];
}

/// <param name="package">The package that the names in the interface refer to.</param>
/// <param name="world">The world that has an import or export with its own name for the interface.</param>
/// <param name="original">The interface that this one is a copy of, because it is imported or exported with another name.</param>
internal sealed class WitInterface(WitPackage package, string name, string? docs, WitSource source, WitWorld? world = null, WitInterface? original = null) : WitScope(package, name, docs, source)
{
    public WitWorld? World { get; } = world;
    public WitInterface? Original { get; } = original;

    /// <summary>Whether the name is only that of an import or export of a world, and not that of an interface in a package.</summary>
    public bool HasPlainName => World is not null;

    /// <summary>The name of the interface in the canonical ABI, such as <c>wasi:http/types@0.3.0</c>.</summary>
    public string Id => HasPlainName ? Name : $"{Package.Namespace}:{Package.Name}/{Name}{(Package.Version is null ? "" : "@" + Package.Version)}";

    /// <summary>Where the body is in the source.</summary>
    public int BodyStart { get; set; }
    public int BodyEnd { get; set; }
}

internal sealed class WitWorld(WitPackage package, string name, string? docs, WitSource source) : WitScope(package, name, docs, source)
{
    public List<WorldItem> Items { get; } = [];
    public List<IncludeDeclaration> Includes { get; } = [];

    /// <summary>Where the types are in the source.</summary>
    public List<(int Start, int End)> TypeDeclarations { get; } = [];
}

/// <summary>An import or export of an interface or a function.</summary>
/// <param name="name">The name that the world gives it. It is null for an interface with its own name.</param>
internal sealed class WorldItem(bool isExport, string? name, WitFunction? function, WitInterface? inlineInterface, InterfaceReference? reference)
{
    public bool IsExport { get; } = isExport;
    public string? Name { get; } = name;
    public WitFunction? Function { get; } = function;
    public WitInterface? InlineInterface { get; } = inlineInterface;
    public InterfaceReference? Reference { get; } = reference;

    /// <summary>Where the function or the inline interface is in the source, without its name.</summary>
    public int Start { get; set; }
    public int End { get; set; }
}

internal sealed class InterfaceReference(string? @namespace, string? package, string? version, string name, int position)
{
    public string? Namespace { get; } = @namespace;
    public string? Package { get; } = package;
    public string? Version { get; } = version;
    public string Name { get; } = name;
    public int Position { get; } = position;
}

internal sealed class UseDeclaration(InterfaceReference target, IReadOnlyList<(string Name, string Alias)> names)
{
    public InterfaceReference Target { get; } = target;
    public IReadOnlyList<(string Name, string Alias)> Names { get; } = names;
}

/// <param name="target">The world.</param>
/// <param name="names">The names of its imports and exports that are different here.</param>
internal sealed class IncludeDeclaration(InterfaceReference target, IReadOnlyDictionary<string, string> names)
{
    public InterfaceReference Target { get; } = target;
    public IReadOnlyDictionary<string, string> Names { get; } = names;
}

internal sealed class WitPackage(string @namespace, string name, string? version)
{
    public string Namespace { get; } = @namespace;
    public string Name { get; } = name;
    public string? Version { get; } = version;
    public bool IsRoot { get; set; }
    public Dictionary<string, WitInterface> Interfaces { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, WitWorld> Worlds { get; } = new(StringComparer.Ordinal);
    public string Id => $"{Namespace}:{Name}{(Version is null ? "" : "@" + Version)}";
}

internal abstract class TypeDefinition(WitScope owner, string name, string? docs)
{
    public WitScope Owner { get; } = owner;
    public string Name { get; } = name;
    public string? Docs { get; } = docs;
}

internal sealed class AliasDefinition(WitScope owner, string name, string? docs, WitType target) : TypeDefinition(owner, name, docs)
{
    public WitType Target { get; set; } = target;
}

/// <summary>A field of a record, or a parameter.</summary>
internal sealed class WitField(string name, string? docs, WitType type)
{
    public string Name { get; } = name;
    public string? Docs { get; } = docs;
    public WitType Type { get; set; } = type;
}

internal sealed class RecordDefinition(WitScope owner, string name, string? docs, IReadOnlyList<WitField> fields) : TypeDefinition(owner, name, docs)
{
    public IReadOnlyList<WitField> Fields { get; } = fields;
}

internal sealed class WitCase(string name, string? docs, WitType? type)
{
    public string Name { get; } = name;
    public string? Docs { get; } = docs;
    public WitType? Type { get; set; } = type;
}

/// <summary>A variant, enum or flags. Only the cases of a variant have types.</summary>
internal sealed class CasesDefinition(WitScope owner, string name, string? docs, CasesKind kind, IReadOnlyList<WitCase> cases) : TypeDefinition(owner, name, docs)
{
    public CasesKind Kind { get; } = kind;
    public IReadOnlyList<WitCase> Cases { get; } = cases;
}

internal enum CasesKind { Variant, Enum, Flags }

internal sealed class ResourceDefinition(WitScope owner, string name, string? docs) : TypeDefinition(owner, name, docs)
{
    public List<WitFunction> Functions { get; } = [];
}

internal enum FunctionKind { Freestanding, Method, Static, Constructor }

internal enum AccessorKind { None, Get, Set }

internal sealed class WitFunction(string name, string? docs, FunctionKind kind, bool isAsync, ResourceDefinition? resource, IReadOnlyList<WitField> parameters, WitType? result, AccessorKind accessor = AccessorKind.None)
{
    /// <summary>The name in the source.</summary>
    public string Name { get; } = name;
    public string? Docs { get; } = docs;
    public FunctionKind Kind { get; } = kind;
    public bool IsAsync { get; } = isAsync;

    /// <summary>Whether the function gets or sets a property.</summary>
    public AccessorKind Accessor { get; } = accessor;
    public ResourceDefinition? Resource { get; } = resource;

    /// <summary>The parameters. The first one of a method is the resource.</summary>
    public IReadOnlyList<WitField> Parameters { get; } = parameters;
    public WitType? Result { get; set; } = result;

    public WitFunction WithName(string name) => name == Name ? this : new WitFunction(name, Docs, Kind, IsAsync, Resource, Parameters, Result, Accessor);

    /// <summary>The name in the canonical ABI, such as <c>[static]response.new</c>.</summary>
    public string CoreName => Kind switch
    {
        FunctionKind.Method => $"[method]{AccessorPrefix}{Resource!.Name}.{Name}",
        FunctionKind.Static => $"[static]{AccessorPrefix}{Resource!.Name}.{Name}",
        FunctionKind.Constructor => $"[constructor]{Resource!.Name}",
        _ => AccessorPrefix + Name,
    };

    private string AccessorPrefix => Accessor switch { AccessorKind.Get => "[get]", AccessorKind.Set => "[set]", _ => "" };
}

internal sealed class WitSource(string path, string text)
{
    public string Path { get; } = path;
    public string Text { get; } = text;
}

/// <summary>An error in a WIT file, or something that the generator doesn't support.</summary>
internal sealed class WitError(string message, WitSource? source, int position) : Exception(message)
{
    public WitSource? File { get; } = source;
    public int Position { get; } = position;
}