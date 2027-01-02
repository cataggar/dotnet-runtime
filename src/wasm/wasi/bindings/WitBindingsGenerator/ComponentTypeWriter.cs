// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Microsoft.Interop.Wit;

/// <summary>
/// Writes a world with the interfaces that it needs as one WIT file, which describes the component to the linker.
/// </summary>
internal static class ComponentTypeWriter
{
    public static string Write(ResolvedWorld resolved, WitResolver resolver)
    {
        WitWorld world = resolved.World;
        var builder = new StringBuilder();
        builder.Append("package ").Append(GetPackageName(world.Package)).Append(";\n");

        WitInterface[] interfaces = [.. resolved.ImportedInterfaces.Concat(resolved.ExportedInterfaces).Where(static @interface => !@interface.HasPlainName).Concat(resolved.Originals).Distinct()];
        foreach (WitInterface @interface in interfaces.Where(@interface => @interface.Package == world.Package))
        {
            AppendInterface(builder, @interface);
        }

        builder.Append("world %").Append(world.Name).Append(" {\n");
        AppendReferences(builder, "import", resolved.ImportedInterfaces, world.Package);

        // The included worlds can be in other packages, where the names of interfaces can mean something else.
        var usedNames = new HashSet<string>();
        foreach (WitWorld declaring in resolved.AllWorlds)
        {
            foreach (UseDeclaration use in declaring.Uses)
            {
                string[] names = [.. use.Names.Where(name => usedNames.Add(name.Alias)).Select(static name => name.Name == name.Alias ? "%" + name.Name : $"%{name.Name} as %{name.Alias}")];
                if (names.Length > 0)
                {
                    builder.Append("use ").Append(GetReference(resolver.FindInterface(use.Target, declaring), world.Package)).Append(".{").Append(string.Join(", ", names)).Append("};\n");
                }
            }

            foreach ((int start, int end) in declaring.TypeDeclarations)
            {
                AppendText(builder, declaring.Source.Text, start, end);
            }
        }

        foreach ((WitWorld owner, WorldItem item, string name) in resolved.NamedItems)
        {
            builder.Append(item.IsExport ? "export %" : "import %").Append(name).Append(": ");
            if (item.Reference is null)
            {
                AppendText(builder, owner.Source.Text, item.Start, item.End);
            }
            else
            {
                builder.Append(GetReference(resolver.FindInterface(item.Reference, owner), world.Package)).Append(";\n");
            }
        }

        AppendReferences(builder, "export", resolved.ExportedInterfaces, world.Package);
        builder.Append("}\n");

        // Linkers for WASI 0.3 have its packages. Some don't expect other definitions of them
        // (https://github.com/wazig-dev/wazig/issues/425).
        foreach (IGrouping<WitPackage, WitInterface> package in interfaces.Where(@interface => @interface.Package != world.Package).GroupBy(static @interface => @interface.Package))
        {
            if (package.Key.Namespace == "wasi" && package.Key.Version?.StartsWith("0.3.", System.StringComparison.Ordinal) == true)
            {
                continue;
            }

            builder.Append("package ").Append(GetPackageName(package.Key)).Append(" {\n");
            foreach (WitInterface @interface in package)
            {
                AppendInterface(builder, @interface);
            }
            builder.Append("}\n");
        }

        return builder.ToString();
    }

    private static string GetPackageName(WitPackage package) => $"{Escape(package.Namespace)}:{Escape(package.Name)}{(package.Version is null ? "" : "@" + package.Version)}";

    // A package can't refer to itself.
    private static string GetReference(WitInterface @interface, WitPackage package) => @interface.Package == package ? "%" + @interface.Name :
        $"{Escape(@interface.Package.Namespace)}:{Escape(@interface.Package.Name)}/{Escape(@interface.Name)}{(@interface.Package.Version is null ? "" : "@" + @interface.Package.Version)}";

    private static string Escape(string name) => name is "as" or "async" or "bool" or "borrow" or "char" or "constructor" or "enum" or "error-context"
        or "export" or "f32" or "f64" or "flags" or "from" or "func" or "future" or "get" or "import" or "include" or "interface" or "list" or "map"
        or "option" or "own" or "package" or "record" or "resource" or "result" or "s16" or "s32" or "s64" or "s8" or "set" or "static" or "stream"
        or "string" or "tuple" or "type" or "u16" or "u32" or "u64" or "u8" or "use" or "variant" or "with" or "world" ? "%" + name : name;

    private static void AppendReferences(StringBuilder builder, string direction, List<WitInterface> interfaces, WitPackage package)
    {
        foreach (WitInterface @interface in interfaces.Where(static @interface => !@interface.HasPlainName))
        {
            builder.Append(direction).Append(' ').Append(GetReference(@interface, package)).Append(";\n");
        }
    }

    private static void AppendInterface(StringBuilder builder, WitInterface @interface)
    {
        builder.Append("interface %").Append(@interface.Name).Append(' ');
        AppendText(builder, @interface.Source.Text, @interface.BodyStart, @interface.BodyEnd);
    }

    // The text of the source without its comments.
    private static void AppendText(StringBuilder builder, string text, int start, int end)
    {
        bool isAtLineStart = false;
        for (int i = start; i < end;)
        {
            if (text[i] == '/' && text[i + 1] == '/')
            {
                while (i < end && text[i] != '\n')
                {
                    i++;
                }
            }
            else if (text[i] == '/' && text[i + 1] == '*')
            {
                int depth = 0;
                do
                {
                    int change = text[i] == '/' && text[i + 1] == '*' ? 1 : text[i] == '*' && text[i + 1] == '/' ? -1 : 0;
                    depth += change;
                    i += change == 0 ? 1 : 2;
                }
                while (depth > 0);
            }
            else if (text[i] is ' ' or '\t' or '\r' or '\n')
            {
                bool hasLineBreak = false;
                for (; i < end && text[i] is ' ' or '\t' or '\r' or '\n'; i++)
                {
                    hasLineBreak |= text[i] == '\n';
                }

                if (!isAtLineStart)
                {
                    builder.Append(hasLineBreak ? '\n' : ' ');
                    isAtLineStart = hasLineBreak;
                }
            }
            else
            {
                builder.Append(text[i++]);
                isAtLineStart = false;
            }
        }

        builder.Append('\n');
    }
}
