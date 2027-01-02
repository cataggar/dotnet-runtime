// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Microsoft.Interop.Wit;

/// <summary>What a world imports or exports, with all names resolved.</summary>
internal sealed class ResolvedWorld(WitWorld world)
{
    public WitWorld World { get; } = world;
    public List<WitInterface> ImportedInterfaces { get; } = [];
    public List<WitFunction> ImportedFunctions { get; } = [];
    public List<WitInterface> ExportedInterfaces { get; } = [];
    public List<WitFunction> ExportedFunctions { get; } = [];

    /// <summary>The world and those that it includes.</summary>
    public List<WitWorld> AllWorlds { get; } = [];

    /// <summary>The items of these worlds that have a name of their own, and that name in this world.</summary>
    public List<(WitWorld Owner, WorldItem Item, string Name)> NamedItems { get; } = [];

    /// <summary>The interfaces that are imported or exported with other names.</summary>
    public HashSet<WitInterface> Originals { get; } = [];
}

/// <summary>Finds the declarations that the names in WIT files refer to.</summary>
internal sealed class WitResolver
{
    private readonly Dictionary<string, WitPackage> _packages = new(StringComparer.Ordinal);
    private readonly Dictionary<WitSource, Dictionary<string, InterfaceReference>> _fileUses = [];
    private readonly HashSet<WitScope> _resolvedScopes = [];
    /// <summary>The types that were found, and whether they are resolved. A type can't contain itself.</summary>
    private readonly Dictionary<TypeDefinition, bool> _definitions = [];
    private readonly HashSet<(WitScope, string)> _usedNames = [];

    /// <param name="sources">The files. Those in a folder <c>deps</c> can only be dependencies of the others.</param>
    public WitResolver(IEnumerable<WitSource> sources)
    {
        // Only one file of a folder has to declare the package.
        foreach (IGrouping<string, WitSource> folder in sources.GroupBy(static source => Path.GetDirectoryName(source.Path) ?? "").OrderBy(static folder => folder.Key, StringComparer.Ordinal))
        {
            string? packageId = folder.Select(WitParser.GetPackageId).FirstOrDefault(static id => id is not null);
            bool isRoot = !folder.Key.Split('/', '\\').Contains("deps");
            WitSource[] files = [.. folder.OrderBy(static source => WitParser.GetPackageId(source) is null).ThenBy(static source => source.Path, StringComparer.Ordinal)];
            foreach (WitSource source in files)
            {
                _fileUses.Add(source, WitParser.Parse(source, _packages, WitParser.GetPackageId(source) ?? packageId));
            }

            if (isRoot && packageId is not null)
            {
                _packages[packageId].IsRoot = true;
            }
        }
    }

    public IEnumerable<WitPackage> Packages => _packages.Values;

    /// <summary>Resolves the world with the name, which can be omitted if there is only one.</summary>
    public ResolvedWorld ResolveWorld(string? name)
    {
        WitWorld[] worlds = [.. _packages.Values.Where(static package => package.IsRoot).SelectMany(static package => package.Worlds.Values)];
        if (!string.IsNullOrEmpty(name))
        {
            worlds = [.. worlds.Where(world => world.Name == name)];
        }

        if (worlds.Length != 1)
        {
            throw new WitError(
                worlds.Length == 0 ? (string.IsNullOrEmpty(name) ? "The WIT files have no world" : $"There is no world '{name}'") :
                $"There is more than one world. Set WitWorld to one of these: {string.Join(", ", worlds.Select(static world => world.Name))}", null, 0);
        }

        var resolved = new ResolvedWorld(worlds[0]);
        AddWorld(resolved, worlds[0], static name => name, []);

        // Interfaces that are only used by others are imported, unless the world exports them.
        foreach (WitInterface imported in resolved.ImportedInterfaces.ToArray())
        {
            AddDependencies(resolved, imported, isExport: false);
        }

        foreach (WitInterface exported in resolved.ExportedInterfaces.ToArray())
        {
            AddDependencies(resolved, exported, isExport: true);
        }

        foreach (WitWorld world in resolved.AllWorlds)
        {
            AddDependencies(resolved, world, isExport: false);
        }

        return resolved;
    }

    private void AddWorld(ResolvedWorld resolved, WitWorld world, Func<string, string> getName, HashSet<WitWorld> including)
    {
        including.Add(world);
        foreach (IncludeDeclaration include in world.Includes)
        {
            WitPackage package = FindPackage(include.Target, world);
            if (!package.Worlds.TryGetValue(include.Target.Name, out WitWorld? included))
            {
                throw new WitError($"There is no world '{include.Target.Name}' in '{package.Id}'", world.Source, include.Target.Position);
            }

            if (including.Contains(included))
            {
                throw new WitError($"The world '{included.Name}' includes itself", world.Source, include.Target.Position);
            }

            AddWorld(resolved, included, name => getName(include.Names.TryGetValue(name, out string? alias) ? alias : name), including);
        }

        including.Remove(world);
        if (!resolved.AllWorlds.Contains(world))
        {
            ResolveScope(world);
            resolved.AllWorlds.Add(world);
        }

        foreach (WorldItem item in world.Items)
        {
            List<WitInterface> interfaces = item.IsExport ? resolved.ExportedInterfaces : resolved.ImportedInterfaces;
            if (item.Name is null)
            {
                Add(interfaces, FindInterface(item.Reference!, world));
                continue;
            }

            // A world can be included more than once.
            string name = getName(item.Name);
            if (resolved.NamedItems.Any(other => other.Name == name && other.Item == item))
            {
                continue;
            }

            if (resolved.NamedItems.Any(other => other.Name == name && other.Item.IsExport == item.IsExport && other.Item.Function?.Accessor == item.Function?.Accessor))
            {
                throw new WitError($"There is more than one {(item.IsExport ? "export" : "import")} '{name}'", world.Source, item.Start);
            }

            resolved.NamedItems.Add((world, item, name));
            if (item.Function is not null)
            {
                ResolveFunction(item.Function, world);
                (item.IsExport ? resolved.ExportedFunctions : resolved.ImportedFunctions).Add(item.Function.WithName(name));
                continue;
            }

            WitInterface original = item.InlineInterface ?? FindInterface(item.Reference!, world);
            if (item.Reference is not null)
            {
                resolved.Originals.Add(original);
            }

            Add(interfaces, original.HasPlainName && original.Name == name ? original : WitParser.Copy(original, name, world));
        }
    }

    private void Add(List<WitInterface> interfaces, WitInterface added)
    {
        ResolveScope(added);
        if (!interfaces.Contains(added))
        {
            interfaces.Add(added);
        }
    }

    private void AddDependencies(ResolvedWorld resolved, WitScope scope, bool isExport)
    {
        foreach (UseDeclaration use in scope.Uses)
        {
            WitInterface target = FindInterface(use.Target, scope);
            if (isExport && resolved.ExportedInterfaces.Contains(target))
            {
                continue;
            }

            if (!resolved.ImportedInterfaces.Contains(target))
            {
                Add(resolved.ImportedInterfaces, target);
                AddDependencies(resolved, target, isExport: false);
            }
        }
    }

    private WitPackage FindPackage(InterfaceReference reference, WitScope scope)
    {
        if (reference.Package is null)
        {
            return scope.Package;
        }

        WitPackage[] packages = [.. _packages.Values.Where(package => package.Namespace == reference.Namespace && package.Name == reference.Package && (reference.Version is null || package.Version == reference.Version))];
        return packages.Length == 1 ? packages[0] :
            throw new WitError($"{(packages.Length == 0 ? "There is no package" : "There is more than one version of the package")} '{new WitPackage(reference.Namespace!, reference.Package, reference.Version).Id}'", scope.Source, reference.Position);
    }

    public WitInterface FindInterface(InterfaceReference reference, WitScope scope)
    {
        if (reference.Package is null && _fileUses[scope.Source].TryGetValue(reference.Name, out InterfaceReference? alias))
        {
            reference = alias;
        }

        WitPackage package = FindPackage(reference, scope);
        return package.Interfaces.TryGetValue(reference.Name, out WitInterface? found) ? found :
            throw new WitError($"There is no interface '{reference.Name}' in '{package.Id}'", scope.Source, reference.Position);
    }

    private void ResolveScope(WitScope scope)
    {
        if (!_resolvedScopes.Add(scope))
        {
            return;
        }

        foreach (TypeDefinition definition in scope.Types)
        {
            if (definition is ResourceDefinition resource)
            {
                foreach (WitFunction function in resource.Functions)
                {
                    ResolveFunction(function, scope);
                }
            }
            else if (!_definitions.ContainsKey(definition))
            {
                ResolveDefinition(definition);
            }
        }

        foreach (WitFunction function in scope.Functions)
        {
            ResolveFunction(function, scope);
        }
    }

    private void ResolveDefinition(TypeDefinition definition)
    {
        _definitions.Add(definition, false);
        switch (definition)
        {
            case RecordDefinition record:
                foreach (WitField field in record.Fields)
                {
                    field.Type = Resolve(field.Type, definition.Owner);
                }
                break;

            case CasesDefinition cases:
                foreach (WitCase @case in cases.Cases)
                {
                    @case.Type = @case.Type is null ? null : Resolve(@case.Type, definition.Owner);
                }
                break;

            case AliasDefinition alias:
                alias.Target = Resolve(alias.Target, definition.Owner);
                break;
        }

        _definitions[definition] = true;
    }

    private void ResolveFunction(WitFunction function, WitScope scope)
    {
        foreach (WitField parameter in function.Parameters)
        {
            parameter.Type = Resolve(parameter.Type, scope);
        }

        function.Result = function.Result is null ? null : Resolve(function.Result, scope);
    }

    private WitType Resolve(WitType type, WitScope scope)
    {
        switch (type)
        {
            case ListType list:
                return new ListType(Resolve(list.Element, scope), list.Length);
            case MapType map:
                return new MapType(map.Key, Resolve(map.Value, scope));
            case OptionType option:
                return new OptionType(Resolve(option.Element, scope));
            case ResultType result:
                return new ResultType(result.Ok is null ? null : Resolve(result.Ok, scope), result.Error is null ? null : Resolve(result.Error, scope));
            case TupleType tuple:
                return new TupleType([.. tuple.Elements.Select(element => Resolve(element, scope))]);
            case ChannelType channel:
                return new ChannelType(channel.IsStream, channel.Element is null ? null : Resolve(channel.Element, scope));
            case UnresolvedType unresolved:
                TypeDefinition definition = FindType(unresolved.Name, scope, unresolved.Position);
                if (definition is ResourceDefinition resource)
                {
                    return new HandleType(resource, unresolved.IsBorrow);
                }

                if (!_definitions.TryGetValue(definition, out bool isResolved))
                {
                    ResolveDefinition(definition);
                }
                else if (!isResolved)
                {
                    throw new WitError($"The type '{definition.Name}' contains itself", scope.Source, unresolved.Position);
                }

                return definition is not AliasDefinition alias ? new DefinedType(definition) :
                    unresolved.IsBorrow && alias.Target is HandleType handle ? new HandleType(handle.Resource, isBorrow: true) :
                    alias.Target;
            default:
                return type;
        }
    }

    private TypeDefinition FindType(string name, WitScope scope, int position)
    {
        foreach (TypeDefinition definition in scope.Types)
        {
            if (definition.Name == name)
            {
                return definition;
            }
        }

        foreach (UseDeclaration use in scope.Uses)
        {
            foreach ((string usedName, string alias) in use.Names)
            {
                if (alias == name)
                {
                    if (!_usedNames.Add((scope, name)))
                    {
                        throw new WitError($"The type '{name}' refers to itself", scope.Source, use.Target.Position);
                    }

                    WitInterface target = FindInterface(use.Target, scope);
                    ResolveScope(target);
                    TypeDefinition found = FindType(usedName, target, use.Target.Position);
                    _usedNames.Remove((scope, name));
                    return found;
                }
            }
        }

        throw new WitError($"There is no type '{name}' in '{scope.Name}'", scope.Source, position);
    }
}